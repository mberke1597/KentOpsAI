using System.Net;
using System.Text;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Services.Ops;
using Kentops.Bff.Services.Prometheus;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kentops.Bff.Tests;

/// <summary>Prometheus HTTP parsing, degradation and cache, against a stub HTTP handler.</summary>
public sealed class PrometheusClientTests
{
    private const string VectorOk =
        """{"status":"success","data":{"resultType":"vector","result":[{"metric":{"service_name":"odeme-api"},"value":[1765549200,"18.2"]},{"metric":{"service_name":"odeme-db"},"value":[1765549200,"NaN"]}]}}""";

    private const string MatrixOk =
        """{"status":"success","data":{"resultType":"matrix","result":[{"metric":{"service_name":"odeme-api"},"values":[[1765545600,"0.4"],[1765549200,"NaN"],[1765552800,"+Inf"]]}]}}""";

    private static (PrometheusClient Client, StubHandler Handler) Build(Func<HttpRequestMessage, HttpResponseMessage> respond, double cacheSeconds = 10)
    {
        var handler = new StubHandler(respond);
        var options = Options.Create(new PrometheusOptions { Url = "http://prometheus.test:9090/", TimeoutSeconds = 0.2, CacheSeconds = cacheSeconds });
        var client = new PrometheusClient(
            new HttpClient(handler),
            new MemoryCache(new MemoryCacheOptions()),
            options,
            NullLogger<PrometheusClient>.Instance);
        return (client, handler);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    [Fact]
    public async Task Instant_ParsesVectorAndDropsNaN()
    {
        var (client, _) = Build(_ => Json(VectorOk));

        var samples = await client.InstantAsync("query", CancellationToken.None);

        var sample = Assert.Single(samples!);
        Assert.Equal("odeme-api", sample.Label("service_name"));
        Assert.Equal(18.2, sample.Value);
        Assert.Equal(1765549200, sample.Timestamp.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task Range_ParsesMatrixAndSpecialValues()
    {
        var (client, _) = Build(_ => Json(MatrixOk));

        var series = await client.RangeAsync("query", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(2), TimeSpan.FromHours(1), CancellationToken.None);

        var points = Assert.Single(series!).Points;
        // NaN is dropped; +Inf is kept as a value.
        Assert.Equal(2, points.Count);
        Assert.Equal(0.4, points[0].Value);
        Assert.True(double.IsPositiveInfinity(points[1].Value));
    }

    [Fact]
    public async Task ErrorAnswers_AreUnavailable_NotExceptions()
    {
        var (httpError, _) = Build(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        Assert.Null(await httpError.InstantAsync("q", CancellationToken.None));

        var (queryError, _) = Build(_ => Json("""{"status":"error","errorType":"bad_data"}"""));
        Assert.Null(await queryError.InstantAsync("q", CancellationToken.None));

        var (transport, _) = Build(_ => throw new HttpRequestException("connection refused"));
        Assert.Null(await transport.RangeAsync("q", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1), TimeSpan.FromHours(1), CancellationToken.None));
    }

    [Fact]
    public async Task SlowPrometheus_TimesOut_AsUnavailable()
    {
        var (client, _) = Build(_ => throw new TaskCanceledException("slow", null, CancellationToken.None));

        var result = await client.InstantAsync("slow-query", CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task Results_AreCachedForTheConfiguredTime()
    {
        var (client, handler) = Build(_ => Json(VectorOk));

        await client.InstantAsync("same", CancellationToken.None);
        await client.InstantAsync("same", CancellationToken.None);
        await client.InstantAsync("other", CancellationToken.None);

        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Request_UsesQueryEndpointWithEncodedPromQl()
    {
        var (client, handler) = Build(_ => Json(VectorOk));

        await client.InstantAsync("sum by (service_name) (rate(x[5m]))", CancellationToken.None);

        Assert.StartsWith("http://prometheus.test:9090/api/v1/query?query=", handler.LastUri);
        Assert.Contains("query=sum%20by%20", handler.LastUri);
    }

    [Fact]
    public void Values_ParsePrometheusSpecials()
    {
        Assert.True(double.IsNaN(PrometheusClient.ParseValue("NaN")));
        Assert.True(double.IsNaN(PrometheusClient.ParseValue(null)));
        Assert.True(double.IsNegativeInfinity(PrometheusClient.ParseValue("-Inf")));
        Assert.Equal(1.5, PrometheusClient.ParseValue("1.5"));
    }

    /// <summary>Records the request and answers from a delegate.</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public string LastUri { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri!.AbsoluteUri;
            return Task.FromResult(respond(request));
        }
    }
}

/// <summary>KPI gauges on /metrics and the hourly snapshot rows.</summary>
public sealed class KpiSnapshotWorkerTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public KpiSnapshotWorkerTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task RunOnce_PublishesGauges_AndWritesSnapshotsOncePerHour()
    {
        await _factory.WithDbAsync(db =>
        {
            db.Incidents.Add(new Incident
            {
                Id = Guid.NewGuid(),
                Number = 1,
                Title = "olay",
                Team = "odeme",
                Services = ["odeme-api"],
                Severity = Severity.Critical,
                Status = IncidentStatus.Open,
                CreatedAt = new DateTimeOffset(2026, 12, 12, 14, 3, 0, TimeSpan.Zero),
                UpdatedAt = new DateTimeOffset(2026, 12, 12, 14, 3, 0, TimeSpan.Zero),
                DedupeKey = "worker-1",
            });
            return db.SaveChangesAsync();
        });
        var worker = new KpiSnapshotWorker(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            _factory.Clock,
            NullLogger<KpiSnapshotWorker>.Instance);

        await worker.RunOnceAsync(CancellationToken.None);

        var metrics = await SnapshotMetricsAsync();
        Assert.Contains("incident_count", metrics);
        Assert.Contains("local_model_ratio", metrics);
        // No resolved incident in the week: MTTR has no value and is not written.
        Assert.DoesNotContain("mttr_minutes", metrics);

        var gauges = await (await _client.GetAsync("/metrics")).Content.ReadAsStringAsync();
        Assert.Contains("kentops_bff_kpi_incident_count 1", gauges);
        Assert.Contains("kentops_bff_kpi_mttr_minutes NaN", gauges);

        var before = metrics.Count;
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal(before, (await SnapshotMetricsAsync()).Count);

        _factory.Clock.Advance(TimeSpan.FromHours(1));
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal(before * 2, (await SnapshotMetricsAsync()).Count);
    }

    private async Task<List<string>> SnapshotMetricsAsync() =>
        await _factory.WithDbAsync(db => db.KpiSnapshots.AsNoTracking().Select(k => k.Metric).ToListAsync());
}
