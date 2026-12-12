using System.Net;
using System.Text.Json;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Tests.Support;
using Kentops.Bff.Services.Prometheus;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Tests;

/// <summary>/bff overview, services, topology, teams, agents, summary and stats, with a fake Prometheus.</summary>
public sealed class OpsReadEndpointTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 14, 33, 0, TimeSpan.Zero);
    private static readonly string[] ReadPaths =
    [
        "/bff/overview", "/bff/summary", "/bff/services", "/bff/services/topology", "/bff/services/odeme-api",
        "/bff/map/features", "/bff/teams", "/bff/agents", "/bff/stats/kpis", "/bff/stats/alarms", "/bff/stats/ai-usage",
    ];

    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public OpsReadEndpointTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static DateTimeOffset At(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static Alert NewAlert(string fingerprint, DateTimeOffset startsAt, string service, string team) => new()
    {
        Id = Guid.NewGuid(),
        Fingerprint = fingerprint,
        Status = AlertStatus.Firing,
        Alertname = "OdemeDbPoolSaturation",
        Service = service,
        Team = team,
        Severity = Severity.Critical,
        StartsAt = startsAt,
        Labels = new() { ["alertname"] = "OdemeDbPoolSaturation" },
        Annotations = new() { ["summary"] = "Havuz doldu" },
        ReceivedAt = startsAt,
    };

    private static Incident NewIncident(
        int number,
        string title,
        string team,
        string[] services,
        Severity severity,
        IncidentStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset? resolvedAt = null,
        DateTimeOffset? firstAction = null) => new()
    {
        Id = Guid.NewGuid(),
        Number = number,
        Title = title,
        Team = team,
        Services = services.ToList(),
        Severity = severity,
        Status = status,
        CreatedAt = createdAt,
        UpdatedAt = resolvedAt ?? createdAt,
        ResolvedAt = resolvedAt,
        FirstOperatorActionAt = firstAction,
        DedupeKey = $"test-{number}",
    };

    /// <summary>
    /// Scenario (UTC, the week of Monday 2026-12-07):
    /// INC-0042 open, critical, odeme-api + odeme-web, created 12 14:03, two alerts, analysis after one minute.
    /// INC-0041 resolved 9 12:00, fix PR merged at 11:00 (closed by AI), first operator action 10:10.
    /// INC-0040 resolved 8 10:00, no fix PR (closed by team).
    /// </summary>
    private async Task SeedScenarioAsync()
    {
        await _factory.WithDbAsync(async db =>
        {
            var inc42 = NewIncident(42, "Ödeme işlemleri başarısız", "odeme", ["odeme-api", "odeme-web"], Severity.Critical, IncidentStatus.Mitigating, At(12, 14, 3));
            var inc41 = NewIncident(41, "Ödeme veritabanı yavaş", "odeme", ["odeme-db"], Severity.Warning, IncidentStatus.Resolved, At(9, 10, 0), At(9, 12, 0), At(9, 10, 10));
            var inc40 = NewIncident(40, "Ödeme sayfası hatası", "odeme", ["odeme-web"], Severity.Warning, IncidentStatus.Resolved, At(8, 9, 0), At(8, 10, 0));
            db.Incidents.AddRange(inc42, inc41, inc40);

            var a1 = NewAlert("fp-1", At(12, 14, 1), "odeme-api", "odeme");
            var a2 = NewAlert("fp-2", At(12, 14, 2), "odeme-api", "odeme");
            var a3 = NewAlert("fp-3", At(9, 9, 50), "odeme-db", "odeme");
            var a4 = NewAlert("fp-4", At(8, 8, 55), "odeme-web", "odeme");
            db.Alerts.AddRange(a1, a2, a3, a4);
            db.IncidentAlerts.AddRange(
                new IncidentAlert { IncidentId = inc42.Id, AlertId = a1.Id },
                new IncidentAlert { IncidentId = inc42.Id, AlertId = a2.Id },
                new IncidentAlert { IncidentId = inc41.Id, AlertId = a3.Id },
                new IncidentAlert { IncidentId = inc40.Id, AlertId = a4.Id });

            db.Analyses.Add(new Analysis
            {
                Id = Guid.NewGuid(),
                IncidentId = inc42.Id,
                Hypothesis = "Baglanti sizintisi",
                PlainSummaryTr = "Yeni surum baglantilari geri vermiyor.",
                Confidence = 0.8,
                NeedsReview = false,
                EvidenceIds = ["ev-1"],
                Model = "qwen2.5:7b",
                CreatedAt = At(12, 14, 4),
            });

            db.FixPrs.Add(new FixPr
            {
                Id = Guid.NewGuid(),
                IncidentId = inc41.Id,
                Repo = "ibb/city-manifests",
                Number = 7,
                Url = "http://gitea.localhost/ibb/city-manifests/pulls/7",
                Branch = "ai/fix-41-image-revert",
                Title = "[KentOps AI] odeme-db: image geri al (INC-0041)",
                Service = "odeme-db",
                ChangeSummary = "image tag 1.4.2 -> 1.4.1",
                Kind = FixPrKind.ImageRevert,
                Status = FixPrStatus.Merged,
                CreatedAt = At(9, 10, 5),
                UpdatedAt = At(9, 11, 0),
            });

            db.AgentRuns.AddRange(
                AgentRun("run-1", "monitoring", At(12, 14, 0), 20000, AgentOutcome.Success),
                AgentRun("run-2", "monitoring", At(12, 13, 0), 22000, AgentOutcome.Success),
                AgentRun("run-3", "monitoring", At(12, 12, 0), 21000, AgentOutcome.Failure),
                AgentRun("run-4", "monitoring", At(12, 11, 0), 19000, AgentOutcome.Success));

            await db.SaveChangesAsync();
        });
    }

    private static AgentRun AgentRun(string id, string agent, DateTimeOffset startedAt, int durationMs, AgentOutcome outcome) => new()
    {
        Id = id,
        Agent = agent,
        Task = "monitor",
        StartedAt = startedAt,
        DurationMs = durationMs,
        Outcome = outcome,
        Steps = [],
        CreatedAt = startedAt,
    };

    /// <summary>Prometheus answers for the scenario: odeme-api is failing and partly up, the other two are healthy.</summary>
    private void SeedMetrics()
    {
        var lastSeen = Now.AddSeconds(-10).ToUnixTimeSeconds();
        var p = _factory.Prometheus;

        // Order matters: the first rule whose text matches wins.
        p.OnInstant("increase(http_server_request_duration_seconds_count{http_response_status_code", FakePrometheusClient.Service("odeme-api", 1200));
        p.OnInstant("histogram_quantile", FakePrometheusClient.Service("odeme-api", 2400));
        p.OnInstant("time() - timestamp", FakePrometheusClient.Service("odeme-api", 1), FakePrometheusClient.Service("odeme-web", 1), FakePrometheusClient.Service("odeme-db", 1));
        p.OnInstant("max by (service_name) (timestamp", FakePrometheusClient.Service("odeme-api", lastSeen), FakePrometheusClient.Service("odeme-web", lastSeen), FakePrometheusClient.Service("odeme-db", lastSeen));
        p.OnInstant("count by (service_name) (http_server_request_duration_seconds_count)", FakePrometheusClient.Service("odeme-api", 2), FakePrometheusClient.Service("odeme-web", 1), FakePrometheusClient.Service("odeme-db", 1));
        p.OnInstant("kentops_llm_external_calls_total", FakePrometheusClient.Labelled(0));
        p.OnInstant("kentops_llm_requests_total", FakePrometheusClient.Labelled(96, ("agent", "monitoring"), ("model", "qwen2.5:7b")));
        p.OnInstant("kentops_llm_tokens_total", FakePrometheusClient.Labelled(180000, ("agent", "monitoring"), ("model", "qwen2.5:7b"), ("direction", "prompt")), FakePrometheusClient.Labelled(22000, ("agent", "monitoring"), ("model", "qwen2.5:7b"), ("direction", "completion")));
        p.OnInstant("kentops_llm_gpu_seconds_total", FakePrometheusClient.Labelled(640, ("agent", "monitoring"), ("model", "qwen2.5:7b")));
        p.OnInstant("kentops_llm_pii_masked_total", FakePrometheusClient.Labelled(31));
        p.OnInstant("5..", FakePrometheusClient.Service("odeme-api", 18.2), FakePrometheusClient.Service("odeme-web", 0.4), FakePrometheusClient.Service("odeme-db", 0));

        p.OnRange("avg_over_time", FakePrometheusClient.ServiceSeries("odeme-db", (At(11, 0, 0), 100), (At(12, 0, 0), 99.8)));
        p.OnRange("5..", FakePrometheusClient.ServiceSeries("odeme-api", (At(12, 13, 0), 0.4), (At(12, 14, 0), 18.2)));
    }

    private async Task<JsonElement> GetAsync(string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await _client.GetAsync(path);
        Assert.True(expected == response.StatusCode, $"{path} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.JsonAsync();
    }

    private static IEnumerable<string> Ids(JsonElement list, string property = "id") =>
        list.EnumerateArray().Select(e => e.GetProperty(property).GetString()!);

    [Fact]
    public async Task Overview_CombinesIncidentsAndMetrics()
    {
        await SeedScenarioAsync();
        SeedMetrics();

        var overview = await GetAsync("/bff/overview");

        Assert.Equal("bad", overview.GetProperty("cityStatus").GetString());
        Assert.Equal(1, overview.GetProperty("openIncidents").GetInt32());
        var active = overview.GetProperty("activeIncidents").EnumerateArray().ToList();
        Assert.Single(active);
        Assert.Equal("INC-0042", active[0].GetProperty("displayId").GetString());
        Assert.Equal(2, active[0].GetProperty("alertCount").GetInt32());

        var kpis = overview.GetProperty("kpis");
        // Alerts 4 / incidents 3 this week; MTTR (120 + 60) / 2 minutes; review and AI response from the scenario.
        Assert.Equal(4.0 / 3.0, kpis.GetProperty("alertToIncidentRatio").GetProperty("value").GetDouble(), 6);
        Assert.Equal(90, kpis.GetProperty("mttrMinutes").GetProperty("value").GetDouble(), 6);
        Assert.Equal("minutes", kpis.GetProperty("mttrMinutes").GetProperty("unit").GetString());
        Assert.Equal(60, kpis.GetProperty("aiResponseSeconds").GetProperty("value").GetDouble(), 6);

        Assert.Equal(1, overview.GetProperty("local").GetProperty("localModelRatio").GetDouble());
        Assert.Equal(0, overview.GetProperty("local").GetProperty("externalCalls").GetInt32());
    }

    [Fact]
    public async Task Services_FilterByTeamStatusAndSynthetic()
    {
        await SeedScenarioAsync();
        SeedMetrics();

        var odeme = await GetAsync("/bff/services?team=odeme");
        Assert.All(odeme.EnumerateArray(), s => Assert.Equal("odeme", s.GetProperty("team").GetString()));

        var bad = await GetAsync("/bff/services?status=bad");
        Assert.Equal(new[] { "odeme-api", "odeme-web" }, Ids(bad).OrderBy(i => i, StringComparer.Ordinal).ToArray());

        var synthetic = await GetAsync("/bff/services?synthetic=true");
        Assert.NotEmpty(synthetic.EnumerateArray());
        Assert.All(synthetic.EnumerateArray(), s => Assert.True(s.GetProperty("synthetic").GetBoolean()));

        await GetAsync("/bff/services?status=unknown", HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ServiceDetail_ListsIncidentsAndFixPrs_AndUnknownIs404()
    {
        await SeedScenarioAsync();
        SeedMetrics();

        var api = await GetAsync("/bff/services/odeme-api");
        Assert.Equal("bad", api.GetProperty("status").GetString());
        Assert.Equal(1, api.GetProperty("openIncidents").GetInt32());
        Assert.Equal(1200, api.GetProperty("usersAffected").GetInt32());
        Assert.Equal("INC-0042", api.GetProperty("incidents")[0].GetProperty("displayId").GetString());
        Assert.Equal("partial", api.GetProperty("up").GetProperty("state").GetString());
        Assert.Equal(18.2, api.GetProperty("errorRate").GetProperty("now").GetDouble(), 6);

        var db = await GetAsync("/bff/services/odeme-db");
        var prs = db.GetProperty("fixPrs").EnumerateArray().ToList();
        Assert.Single(prs);
        Assert.Equal("merged", prs[0].GetProperty("state").GetString());
        Assert.Equal("image_revert", prs[0].GetProperty("kind").GetString());

        await GetAsync("/bff/services/no-such-service", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Topology_HasDependencyEdgesAndStatuses()
    {
        await SeedScenarioAsync();
        SeedMetrics();

        var topology = await GetAsync("/bff/services/topology");

        var edges = topology.GetProperty("edges").EnumerateArray()
            .Select(e => (From: e.GetProperty("from").GetString(), To: e.GetProperty("to").GetString()))
            .ToList();
        Assert.Contains(("odeme-api", "odeme-db"), edges);
        var apiNode = topology.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "odeme-api");
        Assert.Equal("bad", apiNode.GetProperty("status").GetString());
    }

    [Fact]
    public async Task MapFeatures_AreGeoJsonPointsCarryingTheirServiceStatus()
    {
        await SeedScenarioAsync();

        var map = await GetAsync("/bff/map/features");

        Assert.Equal("FeatureCollection", map.GetProperty("type").GetString());
        var features = map.GetProperty("features").EnumerateArray().ToList();
        Assert.Equal(234 + 248 + 2592, features.Count);
        Assert.Equal(features.Count, features.Select(f => f.GetProperty("id").GetString()).Distinct().Count());

        var park = features.First(f => f.GetProperty("properties").GetProperty("kind").GetString() == "park");
        Assert.Equal("Point", park.GetProperty("geometry").GetProperty("type").GetString());
        var coordinates = park.GetProperty("geometry").GetProperty("coordinates");
        Assert.InRange(coordinates[0].GetDouble(), 27.0, 31.0);
        Assert.InRange(coordinates[1].GetDouble(), 40.0, 42.0);
        Assert.Equal("ispark-payment-service", park.GetProperty("properties").GetProperty("serviceId").GetString());
        Assert.Equal("ok", park.GetProperty("properties").GetProperty("status").GetString());
        Assert.Empty(park.GetProperty("properties").GetProperty("incidentIds").EnumerateArray());
    }

    [Fact]
    public async Task Teams_AggregateStatusAndOpenIncidents()
    {
        await SeedScenarioAsync();
        SeedMetrics();

        var teams = await GetAsync("/bff/teams");

        var odeme = teams.EnumerateArray().Single(t => t.GetProperty("id").GetString() == "odeme");
        Assert.Equal("bad", odeme.GetProperty("status").GetString());
        Assert.Equal(1, odeme.GetProperty("openIncidents").GetInt32());
        Assert.Equal("Ödeme Ekibi", odeme.GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Agents_ReportStateFromRunsAndOfflineWithoutRuns()
    {
        await SeedScenarioAsync();

        var agents = await GetAsync("/bff/agents");

        var monitoring = agents.EnumerateArray().Single(a => a.GetProperty("id").GetString() == "monitoring");
        Assert.Equal("idle", monitoring.GetProperty("state").GetString());
        Assert.Equal(4, monitoring.GetProperty("tasksHandled").GetInt32());
        Assert.Equal(0.75, monitoring.GetProperty("successRate").GetDouble(), 6);
        Assert.Equal(20500, monitoring.GetProperty("avgLatencyMs").GetInt32());

        var orchestrator = agents.EnumerateArray().Single(a => a.GetProperty("id").GetString() == "orchestrator");
        Assert.Equal("offline", orchestrator.GetProperty("state").GetString());
        Assert.Equal(0, orchestrator.GetProperty("tasksHandled").GetInt32());
    }

    [Fact]
    public async Task Summary_IsDeterministicTurkishFromData()
    {
        await SeedScenarioAsync();
        SeedMetrics();

        var summary = await GetAsync("/bff/summary");

        Assert.Equal("rules", summary.GetProperty("generatedBy").GetString());
        var texts = summary.GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("id").GetString()!, i => i.GetProperty("textTr").GetString()!);
        Assert.Equal("INC-0042 açık: Ödeme işlemleri başarısız (kritik), 2 alarm bağlı.", texts.Values.Single(t => t.StartsWith("INC-0042", StringComparison.Ordinal)));
        Assert.Equal("Bu hafta 4 alarm 3 olayda toplandı.", texts["alarms-week"]);
        Assert.Equal("Bu hafta 1 olay yapay zeka önerisiyle kapandı.", texts["ai-closed"]);
        Assert.DoesNotContain("metrics-unavailable", texts.Keys);
    }

    [Fact]
    public async Task Degradation_PrometheusDown_EveryReadStillAnswers()
    {
        await SeedScenarioAsync();
        _factory.Prometheus.Down = true;

        foreach (var path in ReadPaths)
        {
            var response = await _client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} answered {(int)response.StatusCode}");
        }

        // Database facts stay; metric fields fall back.
        var api = await GetAsync("/bff/services/odeme-api");
        Assert.Equal("bad", api.GetProperty("status").GetString());
        Assert.Equal("down", api.GetProperty("up").GetProperty("state").GetString());
        Assert.Equal(0, api.GetProperty("errorRate").GetProperty("now").GetDouble());
        Assert.Empty(api.GetProperty("errorRate").GetProperty("hourly").EnumerateArray());

        var summary = await GetAsync("/bff/summary");
        Assert.Contains(summary.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == "metrics-unavailable");

        var overview = await GetAsync("/bff/overview");
        Assert.Equal(1, overview.GetProperty("local").GetProperty("localModelRatio").GetDouble());
        Assert.Equal(1, overview.GetProperty("openIncidents").GetInt32());

        var usage = await GetAsync("/bff/stats/ai-usage?range=24h");
        Assert.Equal(0, usage.GetProperty("gpuSeconds").GetDouble());
    }

    [Fact]
    public async Task Stats_Kpis_DefaultEightWeeksAndValidation()
    {
        await SeedScenarioAsync();

        var kpis = await GetAsync("/bff/stats/kpis");
        var weeks = kpis.GetProperty("weeks").EnumerateArray().ToList();
        Assert.Equal(8, weeks.Count);
        Assert.Equal("2026-12-07", weeks[^1].GetProperty("weekStart").GetString());
        Assert.Equal(3, weeks[^1].GetProperty("incidentCount").GetInt32());
        Assert.Equal(90, weeks[^1].GetProperty("mttrMinutes").GetDouble(), 6);

        var twoWeeks = await GetAsync("/bff/stats/kpis?weeks=2");
        Assert.Equal(2, twoWeeks.GetProperty("weeks").GetArrayLength());

        await GetAsync("/bff/stats/kpis?weeks=0", HttpStatusCode.BadRequest);
        await GetAsync("/bff/stats/kpis?weeks=27", HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Stats_Alarms_ThisWeekAndReduction()
    {
        await SeedScenarioAsync();

        var alarms = await GetAsync("/bff/stats/alarms?weeks=3");

        var thisWeek = alarms.GetProperty("thisWeek");
        Assert.Equal(3, thisWeek.GetProperty("opened").GetInt32());
        Assert.Equal(1, thisWeek.GetProperty("closedByAi").GetInt32());
        Assert.Equal(1, thisWeek.GetProperty("closedByTeam").GetInt32());
        Assert.Equal(1, thisWeek.GetProperty("open").GetInt32());

        var reduction = alarms.GetProperty("reduction");
        Assert.Equal(4, reduction.GetProperty("alerts").GetInt32());
        Assert.Equal(3, reduction.GetProperty("incidents").GetInt32());
        Assert.Equal(4.0 / 3.0, reduction.GetProperty("ratio").GetDouble(), 6);

        var weeks = alarms.GetProperty("weeks").EnumerateArray().ToList();
        Assert.Equal(3, weeks.Count);
        Assert.Equal(4, weeks[^1].GetProperty("opened").GetInt32());
    }

    [Fact]
    public async Task AiUsage_NotionalCostAndProratedBudget()
    {
        await SeedScenarioAsync();
        SeedMetrics();

        var usage = await GetAsync("/bff/stats/ai-usage?range=24h");

        Assert.Equal("24h", usage.GetProperty("range").GetString());
        Assert.Equal(202000, usage.GetProperty("tokens").GetProperty("total").GetDouble());
        Assert.Equal(640, usage.GetProperty("gpuSeconds").GetDouble(), 6);

        // 640 GPU s x 0.0065 TRY = 4.16 TRY, one incident in the last 24 h.
        var cost = usage.GetProperty("cost");
        Assert.Equal(4.16, cost.GetProperty("estimate").GetDouble(), 6);
        Assert.Equal("TRY", cost.GetProperty("currency").GetString());
        Assert.Equal(4.16, cost.GetProperty("perIncident").GetDouble(), 6);
        Assert.Contains("tahmini", cost.GetProperty("method").GetString());

        // Budget: 108000 GPU s per 30 days, so 3600 for 24 h. 640 / 3600 = 17.78 %.
        var budget = usage.GetProperty("budget");
        Assert.Equal(3600, budget.GetProperty("limitGpuSeconds").GetDouble(), 6);
        Assert.Equal(17.78, budget.GetProperty("usedPercent").GetDouble(), 2);

        var byAgent = usage.GetProperty("byAgent").EnumerateArray().Single();
        Assert.Equal("monitoring", byAgent.GetProperty("agent").GetString());
        Assert.Equal(202000, byAgent.GetProperty("tokens").GetDouble());

        Assert.Equal(0, usage.GetProperty("local").GetProperty("externalCalls").GetInt32());
        Assert.Equal(31, usage.GetProperty("local").GetProperty("piiMasked").GetInt32());
        Assert.True(usage.GetProperty("model").GetProperty("local").GetBoolean());

        await GetAsync("/bff/stats/ai-usage?range=5d", HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task HealthyService_StaysOk_AndExposesDailyAvailability()
    {
        await SeedScenarioAsync();
        SeedMetrics();
        // odeme-db has no open incident, is up and has no errors: status ok.
        var db = await GetAsync("/bff/services/odeme-db");
        Assert.Equal("ok", db.GetProperty("status").GetString());
        Assert.Equal(100, db.GetProperty("availability").GetProperty("daily").EnumerateArray().First().GetProperty("value").GetDouble(), 6);
    }

    [Fact]
    public async Task Services_QueryPrometheusWithV1PromQl()
    {
        await SeedScenarioAsync();
        SeedMetrics();

        await GetAsync("/bff/services");
        await GetAsync("/bff/overview");

        Assert.Contains(_factory.Prometheus.Asked, q => q.Contains("histogram_quantile(0.95", StringComparison.Ordinal));
        Assert.Contains(_factory.Prometheus.Asked, q => q.Contains("kentops_llm_external_calls_total", StringComparison.Ordinal));
    }
}
