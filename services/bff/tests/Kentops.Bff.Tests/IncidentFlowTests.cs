using System.Net;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Tests.Support;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Incident create / add alerts / analysis flow and the incidents.events payloads it publishes.</summary>
public sealed class IncidentFlowTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public IncidentFlowTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<Guid> FiringAlertAsync(string fingerprint, string severity = "critical", string service = "odeme-api")
    {
        var response = await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", fingerprint, "2026-12-12T14:33:00Z", severity: severity, service: service)));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var message = (await _factory.DrainOutboxAsync()).On(StreamNames.AlertsIn).Last();
        return Guid.Parse(message.Root.GetProperty("payload").GetProperty("alertId").GetString()!);
    }

    private static object IncidentBody(string title = "odeme-api: bağlantı havuzu doluyor", IEnumerable<Guid>? alertIds = null, string? severity = null, string rule = "same-service-window") => new
    {
        title,
        team = "odeme",
        services = new[] { "odeme-api" },
        alertIds = (alertIds ?? []).ToArray(),
        severity,
        correlation = new { rule, windowSec = 60 },
    };

    private async Task<HttpResponseMessage> CreateIncidentAsync(object body) =>
        await _client.PostAsync("/internal/incidents", HttpHelpers.Body(body));

    [Fact]
    public async Task CreateIncident_AssignsNumberOpenStatusAndMaxAlertSeverity_AndPublishesCreated()
    {
        var alertId = await FiringAlertAsync("fp-1", severity: "critical");

        var response = await CreateIncidentAsync(IncidentBody(alertIds: [alertId]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var incident = await response.JsonAsync();
        Assert.Equal(1, incident.GetProperty("number").GetInt32());
        Assert.Equal("open", incident.GetProperty("status").GetString());
        Assert.Equal("critical", incident.GetProperty("severity").GetString());
        Assert.Equal(alertId.ToString(), incident.GetProperty("alertIds")[0].GetString());

        var message = Assert.Single((await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents));
        var envelope = message.Root;
        Assert.Equal("kentops.incident-event.v1", envelope.GetProperty("schema").GetString());
        Assert.Equal("incident.created", envelope.GetProperty("type").GetString());
        Assert.Null(ContractFiles.ValidationError("streams-envelope.json", envelope));
        var payload = envelope.GetProperty("payload");
        Assert.Null(ContractFiles.ValidationError("incident-event.v1.json", payload));
        Assert.False(payload.TryGetProperty("analysis", out _));
        Assert.Equal(incident.GetProperty("id").GetString(), payload.GetProperty("incidentId").GetString());
    }

    [Fact]
    public async Task CreateIncident_WithoutAlerts_DefaultsSeverityToWarning()
    {
        var response = await CreateIncidentAsync(IncidentBody());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("warning", (await response.JsonAsync()).GetProperty("severity").GetString());
    }

    [Fact]
    public async Task CreateIncident_ExplicitSeverityWinsOverAlerts()
    {
        var alertId = await FiringAlertAsync("fp-2", severity: "critical");

        var response = await CreateIncidentAsync(IncidentBody(alertIds: [alertId], severity: "info"));

        Assert.Equal("info", (await response.JsonAsync()).GetProperty("severity").GetString());
    }

    [Fact]
    public async Task CreateIncident_NumbersIncrease()
    {
        var first = await (await CreateIncidentAsync(IncidentBody())).JsonAsync();
        var second = await (await CreateIncidentAsync(IncidentBody(rule: "other-rule"))).JsonAsync();

        Assert.Equal(1, first.GetProperty("number").GetInt32());
        Assert.Equal(2, second.GetProperty("number").GetInt32());
    }

    [Fact]
    public async Task CreateIncident_WithUnknownAlertId_Returns400()
    {
        var response = await CreateIncidentAsync(IncidentBody(alertIds: [Guid.NewGuid()]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
        Assert.Empty((await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents));
    }

    [Fact]
    public async Task CreateIncident_WithoutCorrelation_Returns400()
    {
        var body = new { title = "t", team = "odeme", services = new[] { "odeme-api" }, alertIds = Array.Empty<Guid>() };

        var response = await CreateIncidentAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.JsonAsync()).GetProperty("errors").TryGetProperty("correlation", out _));
    }

    [Fact]
    public async Task AddAlerts_LinksNewAlertsAndPublishesUpdated()
    {
        var first = await FiringAlertAsync("fp-3");
        var second = await FiringAlertAsync("fp-4", service: "odeme-db");
        var incident = await (await CreateIncidentAsync(IncidentBody(alertIds: [first]))).JsonAsync();
        var id = incident.GetProperty("id").GetString();

        var response = await _client.PostAsync($"/internal/incidents/{id}/alerts",
            HttpHelpers.Body(new { alertIds = new[] { second } }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await response.JsonAsync();
        Assert.Equal(2, updated.GetProperty("alertIds").GetArrayLength());

        var messages = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents);
        Assert.Equal(2, messages.Count);
        var envelope = messages[1].Root;
        Assert.Equal("incident.updated", envelope.GetProperty("type").GetString());
        Assert.Null(ContractFiles.ValidationError("incident-event.v1.json", envelope.GetProperty("payload")));
    }

    [Fact]
    public async Task AddAlerts_ToUnknownIncident_Returns404()
    {
        var alertId = await FiringAlertAsync("fp-5");

        var response = await _client.PostAsync($"/internal/incidents/{Guid.NewGuid()}/alerts",
            HttpHelpers.Body(new { alertIds = new[] { alertId } }));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
    }

    [Fact]
    public async Task AddAnalysis_StoresAnalysisSetsAnalyzingAndPublishesAnalysisReady()
    {
        var incident = await (await CreateIncidentAsync(IncidentBody())).JsonAsync();
        var id = incident.GetProperty("id").GetString();

        var response = await _client.PostAsync($"/internal/incidents/{id}/analysis", HttpHelpers.Body(ValidAnalysis()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var analysis = await response.JsonAsync();
        Assert.Equal(id, analysis.GetProperty("incidentId").GetString());
        Assert.Equal(0.82, analysis.GetProperty("confidence").GetDouble(), 3);

        var refreshed = await _client.GetAsync("/internal/incidents?status=analyzing");
        var list = await refreshed.JsonAsync();
        Assert.Equal(id, list[0].GetProperty("id").GetString());

        var message = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents)[1];
        var envelope = message.Root;
        Assert.Equal("analysis.ready", envelope.GetProperty("type").GetString());
        Assert.Null(ContractFiles.ValidationError("streams-envelope.json", envelope));
        var payload = envelope.GetProperty("payload");
        Assert.Null(ContractFiles.ValidationError("incident-event.v1.json", payload));
        Assert.Equal("analyzing", payload.GetProperty("status").GetString());
        var block = payload.GetProperty("analysis");
        Assert.Equal(analysis.GetProperty("id").GetString(), block.GetProperty("analysisId").GetString());
        Assert.Equal("Ödeme API bağlantıları geri bırakmıyor; havuz doldu.", block.GetProperty("plainSummaryTr").GetString());
        Assert.False(block.GetProperty("needsReview").GetBoolean());
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(-0.1)]
    public async Task AddAnalysis_ConfidenceOutsideZeroToOne_Returns400(double confidence)
    {
        var incident = await (await CreateIncidentAsync(IncidentBody())).JsonAsync();
        var id = incident.GetProperty("id").GetString();
        var body = ValidAnalysis() with { Confidence = confidence };

        var response = await _client.PostAsync($"/internal/incidents/{id}/analysis", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
        Assert.True((await response.JsonAsync()).GetProperty("errors").TryGetProperty("confidence", out _));
    }

    [Fact]
    public async Task AddAnalysis_WithBlankPlainSummaryTr_Returns400()
    {
        var incident = await (await CreateIncidentAsync(IncidentBody())).JsonAsync();
        var id = incident.GetProperty("id").GetString();

        var response = await _client.PostAsync($"/internal/incidents/{id}/analysis",
            HttpHelpers.Body(ValidAnalysis() with { PlainSummaryTr = "   " }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AddAnalysis_ToUnknownIncident_Returns404()
    {
        var response = await _client.PostAsync($"/internal/incidents/{Guid.NewGuid()}/analysis", HttpHelpers.Body(ValidAnalysis()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ListIncidents_FiltersByStatus()
    {
        var incident = await (await CreateIncidentAsync(IncidentBody())).JsonAsync();
        await CreateIncidentAsync(IncidentBody(title: "ikinci", rule: "other-rule"));
        await _client.PostAsync($"/internal/incidents/{incident.GetProperty("id").GetString()}/analysis", HttpHelpers.Body(ValidAnalysis()));

        var open = await (await _client.GetAsync("/internal/incidents?status=open")).JsonAsync();
        var analyzing = await (await _client.GetAsync("/internal/incidents?status=analyzing")).JsonAsync();

        Assert.Equal(1, open.GetArrayLength());
        Assert.Equal(1, analyzing.GetArrayLength());
        Assert.Equal("ikinci", open[0].GetProperty("title").GetString());
    }

    private static Support.AnalysisRequest ValidAnalysis() => new(
        Hypothesis: "Ödeme API bağlantıları geri bırakmıyor",
        PlainSummaryTr: "Ödeme API bağlantıları geri bırakmıyor; havuz doldu.",
        Confidence: 0.82,
        NeedsReview: false,
        EvidenceIds: ["log-1"],
        Model: "qwen2.5:3b",
        AgentRunId: null);
}
