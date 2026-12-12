using System.Net;
using System.Text.Json;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>GET /bff/incidents, GET /bff/incidents/{id}, health probes and the OpenAPI document.</summary>
public sealed class BffReadAndPlatformTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public BffReadAndPlatformTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    /// <summary>Seeds an incident (and optionally one analysis) with explicit timestamps so ordering is deterministic.</summary>
    private async Task<Guid> SeedIncidentAsync(int number, DateTimeOffset createdAt, IncidentStatus status, string title, params Analysis[] analyses)
    {
        var id = Guid.NewGuid();
        await _factory.WithDbAsync(async db =>
        {
            db.Incidents.Add(new Incident
            {
                Id = id,
                Number = number,
                Status = status,
                Title = title,
                Team = "odeme",
                Services = ["odeme-api"],
                Severity = Severity.Critical,
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
            });
            foreach (var analysis in analyses)
            {
                analysis.IncidentId = id;
                db.Analyses.Add(analysis);
            }
            await db.SaveChangesAsync();
        });
        return id;
    }

    private static Analysis NewAnalysis(string summary, DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(),
        Hypothesis = "h",
        PlainSummaryTr = summary,
        Confidence = 0.7,
        NeedsReview = true,
        EvidenceIds = [],
        Model = "qwen2.5:3b",
        CreatedAt = createdAt,
    };

    [Fact]
    public async Task BffIncidents_ListIsNewestFirst_WithLatestAnalysisOrNull()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
        await SeedIncidentAsync(1, t0, IncidentStatus.Analyzing, "eski",
            NewAnalysis("ilk özet", t0.AddMinutes(1)), NewAnalysis("son özet", t0.AddMinutes(2)));
        await SeedIncidentAsync(2, t0.AddHours(1), IncidentStatus.Open, "yeni");

        var list = await (await _client.GetAsync("/bff/incidents")).JsonAsync();

        Assert.Equal(2, list.GetArrayLength());
        Assert.Equal("yeni", list[0].GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, list[0].GetProperty("latestAnalysis").ValueKind);
        var older = list[1];
        Assert.Equal("eski", older.GetProperty("title").GetString());
        var latest = older.GetProperty("latestAnalysis");
        Assert.Equal("son özet", latest.GetProperty("plainSummaryTr").GetString());
        Assert.Equal(0.7, latest.GetProperty("confidence").GetDouble(), 3);
        Assert.Equal("qwen2.5:3b", latest.GetProperty("model").GetString());
        Assert.Equal("critical", older.GetProperty("severity").GetString());
        Assert.Equal("analyzing", older.GetProperty("status").GetString());
        Assert.Equal("2026-12-12T14:00:00.000Z", older.GetProperty("createdAt").GetString());
    }

    [Fact]
    public async Task BffIncidents_StatusFilter_ReturnsOnlyMatches()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
        await SeedIncidentAsync(1, t0, IncidentStatus.Open, "acik");
        await SeedIncidentAsync(2, t0.AddMinutes(5), IncidentStatus.Resolved, "kapali");

        var list = await (await _client.GetAsync("/bff/incidents?status=resolved")).JsonAsync();

        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal("kapali", list[0].GetProperty("title").GetString());
    }

    [Fact]
    public async Task BffIncident_Detail_ListsAlertsWithSummary()
    {
        var at = new DateTimeOffset(2026, 12, 12, 14, 33, 0, TimeSpan.Zero);
        var alert = new Alert
        {
            Id = Guid.NewGuid(),
            Fingerprint = "fp-detail",
            Status = AlertStatus.Firing,
            Alertname = "OdemeDbPoolSaturation",
            Service = "odeme-api",
            Team = "odeme",
            Severity = Severity.Critical,
            StartsAt = at,
            Labels = new() { ["alertname"] = "OdemeDbPoolSaturation" },
            Annotations = new() { ["summary"] = "Havuz doldu" },
            ReceivedAt = at,
        };
        var incidentId = await SeedIncidentAsync(1, at, IncidentStatus.Open, "detay");
        await _factory.WithDbAsync(async db =>
        {
            db.Alerts.Add(alert);
            db.IncidentAlerts.Add(new IncidentAlert { IncidentId = incidentId, AlertId = alert.Id });
            await db.SaveChangesAsync();
        });

        var response = await _client.GetAsync($"/bff/incidents/{incidentId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await response.JsonAsync();
        Assert.Equal("detay", detail.GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("latestAnalysis").ValueKind);
        var view = Assert.Single(detail.GetProperty("alerts").EnumerateArray());
        Assert.Equal(alert.Id.ToString(), view.GetProperty("alertId").GetString());
        Assert.Equal("OdemeDbPoolSaturation", view.GetProperty("alertname").GetString());
        Assert.Equal("firing", view.GetProperty("status").GetString());
        Assert.Equal("Havuz doldu", view.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task BffIncident_UnknownId_Returns404()
    {
        var response = await _client.GetAsync($"/bff/incidents/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Healthz_IsAlwaysOk()
    {
        _factory.Redis.Available = false;

        var response = await _client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Readyz_Returns200WhenPostgresAndRedisAreReachable()
    {
        var response = await _client.GetAsync("/readyz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Readyz_Returns503WhenRedisIsDown()
    {
        _factory.Redis.Available = false;

        var response = await _client.GetAsync("/readyz");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task OpenApi_ContainsEveryImplementedPathFromBothContracts()
    {
        var document = await (await _client.GetAsync("/openapi/v1.json")).JsonAsync();
        var served = document.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToHashSet();

        // contracts v1: paths marked `x-status: planned` arrive in Phase 4 and are skipped here.
        var contracted = ContractFiles.ImplementedOpenApiPaths("contracts/internal-api.openapi.yaml")
            .Concat(ContractFiles.ImplementedOpenApiPaths("contracts/bff-api.openapi.yaml"))
            .ToList();

        Assert.NotEmpty(contracted);
        foreach (var path in contracted)
        {
            Assert.Contains(path, served);
        }
    }

    [Fact]
    public async Task Metrics_AreExposedInPrometheusFormat()
    {
        await _client.GetAsync("/healthz");

        var response = await _client.GetAsync("/metrics");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("http_request_duration_seconds", text);
    }
}
