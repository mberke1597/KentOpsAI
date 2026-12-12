using System.Net;
using System.Text.Json;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>GET /bff/incidents filters and detail sections, timeline, evidence, suggestions, alert resolver and fix PRs.</summary>
public sealed class IncidentReadEndpointTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);

    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public IncidentReadEndpointTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<Guid> SeedIncidentAsync(
        int number,
        DateTimeOffset createdAt,
        IncidentStatus status = IncidentStatus.Open,
        string team = "odeme",
        string[]? services = null,
        Severity severity = Severity.Critical,
        string title = "Odeme islemleri basarisiz",
        DateTimeOffset? resolvedAt = null)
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
                Team = team,
                Services = (services ?? ["odeme-api"]).ToList(),
                Severity = severity,
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
                ResolvedAt = resolvedAt,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private async Task<Guid> SeedAlertAsync(Guid incidentId, string fingerprint, DateTimeOffset startsAt, string service = "odeme-api")
    {
        var alert = new Alert
        {
            Id = Guid.NewGuid(),
            Fingerprint = fingerprint,
            Status = AlertStatus.Firing,
            Alertname = "OdemeDbPoolSaturation",
            Service = service,
            Team = "odeme",
            Severity = Severity.Critical,
            StartsAt = startsAt,
            Labels = new() { ["alertname"] = "OdemeDbPoolSaturation" },
            Annotations = new() { ["summary"] = "Havuz doldu" },
            ReceivedAt = startsAt,
        };
        await _factory.WithDbAsync(async db =>
        {
            db.Alerts.Add(alert);
            db.IncidentAlerts.Add(new IncidentAlert { IncidentId = incidentId, AlertId = alert.Id });
            await db.SaveChangesAsync();
        });
        return alert.Id;
    }

    private static Analysis NewAnalysis(Guid incidentId, string summary, DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(),
        IncidentId = incidentId,
        Hypothesis = "baglanti sizintisi",
        PlainSummaryTr = summary,
        Confidence = 0.82,
        NeedsReview = false,
        EvidenceIds = ["ev-1", "ev-2"],
        Model = "qwen2.5:7b",
        AgentRunId = "run-1",
        CreatedAt = createdAt,
    };

    [Fact]
    public async Task List_FiltersByTeamServiceAndSeverity()
    {
        await SeedIncidentAsync(1, T0, team: "odeme", services: ["odeme-api"], severity: Severity.Critical);
        await SeedIncidentAsync(2, T0.AddMinutes(1), team: "odeme", services: ["odeme-web"], severity: Severity.Warning);
        await SeedIncidentAsync(3, T0.AddMinutes(2), team: "kimlik", services: ["odeme-api"], severity: Severity.Critical);

        var byTeam = await (await _client.GetAsync("/bff/incidents?team=odeme")).JsonAsync();
        var byService = await (await _client.GetAsync("/bff/incidents?service=odeme-api")).JsonAsync();
        var bySeverity = await (await _client.GetAsync("/bff/incidents?severity=warning")).JsonAsync();
        var combined = await (await _client.GetAsync("/bff/incidents?team=odeme&service=odeme-api&severity=critical")).JsonAsync();

        Assert.Equal(2, byTeam.GetArrayLength());
        Assert.Equal(2, byService.GetArrayLength());
        Assert.Equal(1, bySeverity.GetArrayLength());
        Assert.Equal("INC-0001", combined[0].GetProperty("displayId").GetString());
        Assert.Equal(1, combined.GetArrayLength());
    }

    [Fact]
    public async Task List_LimitDefaultsTo50AndIsValidated()
    {
        for (var i = 1; i <= 3; i++)
        {
            await SeedIncidentAsync(i, T0.AddMinutes(i));
        }

        var limited = await (await _client.GetAsync("/bff/incidents?limit=2")).JsonAsync();
        var zero = await _client.GetAsync("/bff/incidents?limit=0");
        var tooBig = await _client.GetAsync("/bff/incidents?limit=201");
        var badSeverity = await _client.GetAsync("/bff/incidents?severity=fatal");

        Assert.Equal(2, limited.GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badSeverity.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(zero));
    }

    [Fact]
    public async Task List_SummaryCarriesV1Fields()
    {
        var id = await SeedIncidentAsync(42, T0, IncidentStatus.Mitigating, title: "Odeme");
        await SeedAlertAsync(id, "fp-list", T0);
        await _factory.WithDbAsync(async db =>
        {
            db.Analyses.Add(NewAnalysis(id, "Yeni surum baglanti sizdiriyor.", T0.AddMinutes(1)));
            db.FixPrs.Add(NewFixPr(id, 7, FixPrStatus.Open, T0.AddMinutes(2)));
            await db.SaveChangesAsync();
        });

        var item = (await (await _client.GetAsync("/bff/incidents")).JsonAsync())[0];

        Assert.Equal("INC-0042", item.GetProperty("displayId").GetString());
        Assert.Equal("Yeni surum baglanti sizdiriyor.", item.GetProperty("summaryTr").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("usersAffected").ValueKind);
        Assert.Equal(1, item.GetProperty("alertCount").GetInt32());
        Assert.Equal("waiting", item.GetProperty("fixPrState").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("resolvedAt").ValueKind);
        var analysis = item.GetProperty("latestAnalysis");
        Assert.Equal(0.82, analysis.GetProperty("confidence").GetDouble(), 3);
        Assert.False(analysis.GetProperty("needsReview").GetBoolean());
        Assert.Equal("run-1", analysis.GetProperty("agentRunId").GetString());
        Assert.Equal(2, analysis.GetProperty("evidenceIds").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, analysis.GetProperty("rootCauseCategory").ValueKind);
    }

    [Fact]
    public async Task Detail_CarriesEvidenceSuggestionFixPrsAndMttr()
    {
        var resolved = T0.AddMinutes(30);
        var id = await SeedIncidentAsync(5, T0, IncidentStatus.Resolved, resolvedAt: resolved);
        await SeedAlertAsync(id, "fp-detail", T0);
        await _factory.WithDbAsync(async db =>
        {
            db.EvidenceItems.Add(new EvidenceItem
            {
                Id = Guid.NewGuid(),
                IncidentId = id,
                EvidenceId = "ev-1",
                Kind = EvidenceKind.Log,
                Source = "loki",
                Query = "{service_name=\"odeme-api\"}",
                Excerpt = "Connection is not available",
                Ts = T0.AddMinutes(-1),
                CreatedAt = T0,
            });
            db.Suggestions.Add(new Suggestion
            {
                Id = Guid.NewGuid(),
                IncidentId = id,
                Steps = [new SuggestionStep(1, "Goruntu etiketini geri al", "allowed")],
                RunbookIds = ["odeme-db-pool-exhaustion"],
                SimilarSkillCards = [new SimilarSkillCard("sc-odeme-db-pool", "Baglanti sizintisi", "odeme", 0.91)],
                CreatedAt = T0.AddMinutes(3),
            });
            db.FixPrs.Add(NewFixPr(id, 7, FixPrStatus.Merged, T0.AddMinutes(4)));
            db.Postmortems.Add(new Postmortem { Id = Guid.NewGuid(), IncidentId = id, Markdown = "# Ozet", CreatedAt = T0.AddMinutes(40) });
            await db.SaveChangesAsync();
        });

        var detail = await (await _client.GetAsync($"/bff/incidents/{id}")).JsonAsync();

        var evidence = Assert.Single(detail.GetProperty("evidence").EnumerateArray());
        Assert.Equal("ev-1", evidence.GetProperty("id").GetString());
        Assert.Equal("log", evidence.GetProperty("kind").GetString());
        Assert.Equal("loki", evidence.GetProperty("source").GetString());
        var suggestion = detail.GetProperty("suggestion");
        Assert.Equal("allowed", suggestion.GetProperty("steps")[0].GetProperty("guard").GetString());
        Assert.Equal("sc-odeme-db-pool", suggestion.GetProperty("similarSkillCards")[0].GetProperty("id").GetString());
        var fixPr = Assert.Single(detail.GetProperty("fixPrs").EnumerateArray());
        Assert.Equal("merged", fixPr.GetProperty("state").GetString());
        Assert.Equal("image_revert", fixPr.GetProperty("kind").GetString());
        Assert.Equal("[KentOps AI] odeme-api fix 7", fixPr.GetProperty("title").GetString());
        Assert.Equal("# Ozet", detail.GetProperty("postmortemMarkdown").GetString());
        Assert.Equal(30, detail.GetProperty("mttrMinutes").GetDouble(), 3);
        var affected = Assert.Single(detail.GetProperty("affectedServices").EnumerateArray());
        Assert.Equal("odeme-api", affected.GetProperty("id").GetString());
        Assert.Equal("ok", affected.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Detail_WithoutArtifacts_HasNullSuggestionAndEmptyLists()
    {
        var id = await SeedIncidentAsync(6, T0);

        var detail = await (await _client.GetAsync($"/bff/incidents/{id}")).JsonAsync();

        Assert.Equal(JsonValueKind.Null, detail.GetProperty("suggestion").ValueKind);
        Assert.Equal(0, detail.GetProperty("evidence").GetArrayLength());
        Assert.Equal(0, detail.GetProperty("fixPrs").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("mttrMinutes").ValueKind);
        // Open critical incident: the affected service is bad.
        Assert.Equal("bad", detail.GetProperty("affectedServices")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Timeline_IsOldestFirstAndCoversStoredEvents()
    {
        var id = await SeedIncidentAsync(8, T0, IncidentStatus.Resolved, resolvedAt: T0.AddMinutes(10));
        await SeedAlertAsync(id, "fp-timeline", T0.AddMinutes(-1));
        await _factory.WithDbAsync(async db =>
        {
            db.Deployments.Add(new Deployment
            {
                Id = Guid.NewGuid(),
                Service = "odeme-api",
                ImageTag = "1.4.2",
                PreviousImageTag = "1.4.1",
                DeployedAt = T0.AddMinutes(-10),
                Source = DeploymentSource.Argocd,
                CreatedAt = T0,
            });
            db.Analyses.Add(NewAnalysis(id, "Analiz", T0.AddMinutes(2)));
            db.Suggestions.Add(new Suggestion { Id = Guid.NewGuid(), IncidentId = id, Steps = [], RunbookIds = [], SimilarSkillCards = [], CreatedAt = T0.AddMinutes(3) });
            db.FixPrs.Add(NewFixPr(id, 9, FixPrStatus.Open, T0.AddMinutes(4)));
            db.Feedback.Add(new Feedback { Id = Guid.NewGuid(), IncidentId = id, Verdict = "corrected", Comment = "Sertifika", Operator = "yonetici/odeme", CreatedAt = T0.AddMinutes(5) });
            await db.SaveChangesAsync();
        });

        var timeline = await (await _client.GetAsync($"/bff/incidents/{id}/timeline")).JsonAsync();

        var types = timeline.EnumerateArray().Select(e => e.GetProperty("type").GetString()!).ToList();
        Assert.Equal(
            new List<string> { "deploy", "alert_firing", "incident_created", "analysis_ready", "suggestion_ready", "fix_pr_opened", "feedback", "incident_resolved" },
            types);
        var timestamps = timeline.EnumerateArray().Select(e => e.GetProperty("ts").GetDateTimeOffset()).ToList();
        Assert.Equal(timestamps.OrderBy(t => t).ToList(), timestamps);
        Assert.Equal("release-bot", timeline[0].GetProperty("actor").GetString());
    }

    [Fact]
    public async Task Timeline_UnknownIncident_Returns404()
    {
        var response = await _client.GetAsync($"/bff/incidents/{Guid.NewGuid()}/timeline");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
    }

    [Fact]
    public async Task Evidence_ReturnsItemsOldestFirst_AndUnknownIsNotFound()
    {
        var id = await SeedIncidentAsync(10, T0);
        await _factory.WithDbAsync(async db =>
        {
            db.EvidenceItems.Add(new EvidenceItem { Id = Guid.NewGuid(), IncidentId = id, EvidenceId = "late", Kind = EvidenceKind.Metric, Source = "prometheus", Excerpt = "used=20", Ts = T0.AddMinutes(2), CreatedAt = T0 });
            db.EvidenceItems.Add(new EvidenceItem { Id = Guid.NewGuid(), IncidentId = id, EvidenceId = "early", Kind = EvidenceKind.InfraEvent, Source = "argocd", Excerpt = "sync", Ts = T0, CreatedAt = T0 });
            await db.SaveChangesAsync();
        });

        var items = await (await _client.GetAsync($"/bff/incidents/{id}/evidence")).JsonAsync();
        var missing = await _client.GetAsync($"/bff/incidents/{Guid.NewGuid()}/evidence");

        Assert.Equal("early", items[0].GetProperty("id").GetString());
        Assert.Equal("infra_event", items[0].GetProperty("kind").GetString());
        Assert.Equal("late", items[1].GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Suggestions_ReturnsLatest_AndNotFoundWhenNoneOrUnknown()
    {
        var id = await SeedIncidentAsync(11, T0);
        var none = await _client.GetAsync($"/bff/incidents/{id}/suggestions");
        await _factory.WithDbAsync(async db =>
        {
            db.Suggestions.Add(new Suggestion { Id = Guid.NewGuid(), IncidentId = id, Steps = [new SuggestionStep(1, "eski", null)], RunbookIds = [], SimilarSkillCards = [], CreatedAt = T0 });
            db.Suggestions.Add(new Suggestion { Id = Guid.NewGuid(), IncidentId = id, Steps = [new SuggestionStep(1, "yeni", "needs_approval")], RunbookIds = [], SimilarSkillCards = [], CreatedAt = T0.AddMinutes(1) });
            await db.SaveChangesAsync();
        });

        var latest = await (await _client.GetAsync($"/bff/incidents/{id}/suggestions")).JsonAsync();
        var unknown = await _client.GetAsync($"/bff/incidents/{Guid.NewGuid()}/suggestions");

        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        Assert.Equal("yeni", latest.GetProperty("steps")[0].GetProperty("titleTr").GetString());
        Assert.Equal("needs_approval", latest.GetProperty("steps")[0].GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task AlertResolver_ReturnsLatestIncidentForFingerprint_AndNotFoundOtherwise()
    {
        var older = await SeedIncidentAsync(20, T0);
        var newer = await SeedIncidentAsync(21, T0.AddHours(1));
        await SeedAlertAsync(older, "fp-shared", T0);
        await SeedAlertAsync(newer, "fp-shared", T0.AddHours(1));

        var found = await (await _client.GetAsync("/bff/alerts/fp-shared/incident")).JsonAsync();
        var missing = await _client.GetAsync("/bff/alerts/fp-unknown/incident");

        Assert.Equal(newer.ToString(), found.GetProperty("incidentId").GetString());
        Assert.Equal(21, found.GetProperty("number").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task FixPrs_FiltersByPublicStateAndValidatesIt()
    {
        var id = await SeedIncidentAsync(30, T0);
        await _factory.WithDbAsync(async db =>
        {
            db.FixPrs.Add(NewFixPr(id, 1, FixPrStatus.Open, T0));
            db.FixPrs.Add(NewFixPr(id, 2, FixPrStatus.Merged, T0.AddMinutes(1)));
            db.FixPrs.Add(NewFixPr(id, 3, FixPrStatus.Closed, T0.AddMinutes(2)));
            await db.SaveChangesAsync();
        });

        var all = await (await _client.GetAsync("/bff/fix-prs")).JsonAsync();
        var waiting = await (await _client.GetAsync("/bff/fix-prs?state=waiting")).JsonAsync();
        var merged = await (await _client.GetAsync($"/bff/fix-prs?state=merged&incidentId={id}")).JsonAsync();
        var invalid = await _client.GetAsync("/bff/fix-prs?state=open");

        Assert.Equal(3, all.GetArrayLength());
        Assert.Equal(3, all[0].GetProperty("number").GetInt32());
        Assert.Equal(1, waiting.GetArrayLength());
        Assert.Equal("waiting", waiting[0].GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, waiting[0].GetProperty("approver").ValueKind);
        Assert.Equal(2, merged[0].GetProperty("number").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    private static FixPr NewFixPr(Guid incidentId, int number, FixPrStatus status, DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(),
        IncidentId = incidentId,
        Repo = "ibb/city-manifests",
        Number = number,
        Url = $"http://gitea.localhost/ibb/city-manifests/pulls/{number}",
        Branch = $"ai/fix-{number}",
        Title = $"[KentOps AI] odeme-api fix {number}",
        Service = "odeme-api",
        ChangeSummary = "image tag 1.4.2 -> 1.4.1",
        Kind = FixPrKind.ImageRevert,
        Status = status,
        CreatedAt = createdAt,
        UpdatedAt = createdAt.AddMinutes(1),
    };
}
