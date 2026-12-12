using Kentops.Bff.Domain.Model;
using Kentops.Bff.Services.Ops;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Up state: unknown when there is no telemetry to judge by, down only when a known service went silent. Model names from config.</summary>
public sealed class OpsUpStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);

    private static Service Svc(string id, bool placeholder = false) => new() { Id = id, DisplayName = id, TeamId = "odeme", Placeholder = placeholder };

    private static OpsCatalog Catalog(params Service[] services) =>
        new([], services, [], [], [], []);

    private static ServiceMetrics Metrics(bool available, string[] seen, string[] seenLastDay) => new(
        available,
        new Dictionary<string, double>(), new Dictionary<string, double>(),
        seen.ToDictionary(s => s, _ => Now.ToUnixTimeSeconds() - 5),
        seenLastDay.ToHashSet(),
        seen.ToDictionary(s => s, _ => 2), seen.ToDictionary(s => s, _ => 2),
        new Dictionary<string, double>(),
        new Dictionary<string, IReadOnlyList<SeriesPointDto>>(), new Dictionary<string, IReadOnlyList<SeriesPointDto>>(),
        new Dictionary<string, IReadOnlyList<DailyPointDto>>());

    private static Dictionary<string, ServiceComputed> Compute(OpsCatalog catalog, ServiceMetrics metrics) =>
        OpsReadService.ComputeAll(catalog, metrics, Now).ToDictionary(c => c.Service.Id);

    [Fact]
    public void NoTelemetryAtAll_IsUnknown_AndStatusStaysOk()
    {
        var all = Compute(Catalog(Svc("odeme-api"), Svc("otopark-api", placeholder: true)), Metrics(true, ["odeme-api"], ["odeme-api"]));
        Assert.Equal("up", all["odeme-api"].Up.State);
        Assert.Equal("unknown", all["otopark-api"].Up.State);
        Assert.Equal("ok", all["otopark-api"].Status);
    }

    [Fact]
    public void SeenYesterdayButSilentNow_IsDown_AndBad()
    {
        var all = Compute(Catalog(Svc("odeme-api")), Metrics(true, [], ["odeme-api"]));
        Assert.Equal("down", all["odeme-api"].Up.State);
        Assert.Equal("bad", all["odeme-api"].Status);
    }

    [Fact]
    public void PrometheusUnreachable_IsUnknown_NeverDown()
    {
        var all = Compute(Catalog(Svc("odeme-api")), ServiceMetrics.Unavailable);
        Assert.Equal("unknown", all["odeme-api"].Up.State);
        Assert.Equal("ok", all["odeme-api"].Status);
    }

    [Fact]
    public void ModelNames_ComeFromConfigAndGateway_NotFromCode()
    {
        var configured = new AiUsageOptions { ModelName = "qwen2.5:3b", EmbeddingModel = "nomic-embed-text" };
        Assert.Equal(("qwen2.5:3b", "nomic-embed-text"), AiModelResolver.Resolve(configured, ["nomic-embed-text:latest", "qwen2.5:3b"]));
        // No config: the gateway list decides which one is the embedding model.
        Assert.Equal(("qwen2.5:3b", "nomic-embed-text"), AiModelResolver.Resolve(new AiUsageOptions(), ["qwen2.5:3b", "nomic-embed-text:latest"]));
        // Gateway unreachable: configured names. Nothing at all: empty, never a baked-in default.
        Assert.Equal(("qwen2.5:3b", "nomic-embed-text"), AiModelResolver.Resolve(configured, null));
        Assert.Equal(("", ""), AiModelResolver.Resolve(new AiUsageOptions(), null));
    }
}
