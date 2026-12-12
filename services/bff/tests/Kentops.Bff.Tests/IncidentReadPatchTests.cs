using System.Net;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>GET and PATCH /internal/incidents/{id}, and the status and since filters of GET /internal/incidents.</summary>
public sealed class IncidentReadPatchTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public IncidentReadPatchTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<string> CreateIncidentAsync(string rule = "rule-a")
    {
        var response = await _client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "Ödeme işlemleri başarısız",
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule, windowSec = 0 },
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("id").GetString()!;
    }

    private Task<HttpResponseMessage> PatchAsync(string id, object body) =>
        _client.SendAsync(new HttpRequestMessage(HttpMethod.Patch, $"/internal/incidents/{id}") { Content = HttpHelpers.Body(body) });

    private async Task<int> IncidentEventCountAsync() =>
        (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents).Count;

    [Fact]
    public async Task GetIncident_ReturnsStateAndLinkedAlertIds()
    {
        var id = await CreateIncidentAsync();

        var response = await _client.GetAsync($"/internal/incidents/{id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var incident = await response.JsonAsync();
        Assert.Equal(id, incident.GetProperty("id").GetString());
        Assert.Equal("open", incident.GetProperty("status").GetString());
        Assert.Equal(1, incident.GetProperty("number").GetInt32());
        Assert.Equal(0, incident.GetProperty("alertIds").GetArrayLength());
    }

    [Fact]
    public async Task GetIncident_UnknownId_Returns404Problem()
    {
        var response = await _client.GetAsync($"/internal/incidents/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
    }

    [Fact]
    public async Task PatchStatus_ForwardTransition_PublishesIncidentUpdated()
    {
        var id = await CreateIncidentAsync();
        var before = await IncidentEventCountAsync();

        var response = await PatchAsync(id, new { status = "mitigating" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("mitigating", (await response.JsonAsync()).GetProperty("status").GetString());
        var messages = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents);
        Assert.Equal(before + 1, messages.Count);
        var payload = IncidentEvents.AssertValid(messages[^1], StreamSchemas.IncidentUpdated);
        Assert.Equal("mitigating", payload.GetProperty("status").GetString());
        Assert.Equal(id, payload.GetProperty("incidentId").GetString());
    }

    [Fact]
    public async Task PatchStatusToResolved_SetsResolvedAt_AndPublishesIncidentResolved()
    {
        var id = await CreateIncidentAsync();

        var response = await PatchAsync(id, new { status = "resolved" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var message = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents)[^1];
        var payload = IncidentEvents.AssertValid(message, StreamSchemas.IncidentResolved);
        Assert.Equal("resolved", payload.GetProperty("status").GetString());
        var resolvedAt = await _factory.WithDbAsync(db => db.Incidents.Where(i => i.Id == Guid.Parse(id)).Select(i => i.ResolvedAt).SingleAsync());
        Assert.NotNull(resolvedAt);
    }

    [Fact]
    public async Task PatchStatus_BackwardsOrFromResolved_Returns422AndWritesNothing()
    {
        var id = await CreateIncidentAsync();
        await PatchAsync(id, new { status = "mitigating" });
        var before = await IncidentEventCountAsync();

        var backwards = await PatchAsync(id, new { status = "analyzing" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, backwards.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(backwards));

        await PatchAsync(id, new { status = "resolved" });
        var fromResolved = await PatchAsync(id, new { status = "open" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, fromResolved.StatusCode);
        Assert.Equal("resolved", (await (await _client.GetAsync($"/internal/incidents/{id}")).JsonAsync()).GetProperty("status").GetString());
        Assert.Equal(before + 1, await IncidentEventCountAsync());
    }

    [Fact]
    public async Task PatchSameStatus_Returns200AndPublishesNothing()
    {
        var id = await CreateIncidentAsync();
        var before = await IncidentEventCountAsync();

        var response = await PatchAsync(id, new { status = "open" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(before, await IncidentEventCountAsync());
    }

    [Fact]
    public async Task PatchSeverityAndTitle_PublishesIncidentUpdated()
    {
        var id = await CreateIncidentAsync();

        var response = await PatchAsync(id, new { severity = "critical", title = "  Ödeme API havuzu doldu  " });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var incident = await response.JsonAsync();
        Assert.Equal("critical", incident.GetProperty("severity").GetString());
        Assert.Equal("Ödeme API havuzu doldu", incident.GetProperty("title").GetString());
        var message = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents)[^1];
        IncidentEvents.AssertValid(message, StreamSchemas.IncidentUpdated);
    }

    [Fact]
    public async Task PatchWithoutFields_Returns400()
    {
        var id = await CreateIncidentAsync();

        var response = await PatchAsync(id, new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.JsonAsync()).GetProperty("errors").TryGetProperty("body", out _));
    }

    [Fact]
    public async Task PatchUnknownIncident_Returns404()
    {
        var response = await PatchAsync(Guid.NewGuid().ToString(), new { status = "mitigating" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ListIncidents_FiltersByStatusAndSince()
    {
        var first = await CreateIncidentAsync("rule-first");
        var second = await CreateIncidentAsync("rule-second");
        _factory.Clock.Advance(TimeSpan.FromMinutes(10));
        await PatchAsync(second, new { status = "mitigating" });

        var byStatus = await (await _client.GetAsync("/internal/incidents?status=mitigating")).JsonAsync();
        Assert.Equal(1, byStatus.GetArrayLength());
        Assert.Equal(second, byStatus[0].GetProperty("id").GetString());

        var since = await (await _client.GetAsync("/internal/incidents?since=2026-12-12T14:40:00Z")).JsonAsync();
        Assert.Equal(1, since.GetArrayLength());
        Assert.Equal(second, since[0].GetProperty("id").GetString());

        var all = await (await _client.GetAsync("/internal/incidents")).JsonAsync();
        Assert.Equal(2, all.GetArrayLength());
        Assert.Contains(all.EnumerateArray(), i => i.GetProperty("id").GetString() == first);
    }

    [Fact]
    public async Task ListIncidents_InvalidSince_Returns400()
    {
        var response = await _client.GetAsync("/internal/incidents?since=dun");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
    }

    [Theory]
    [InlineData(IncidentStatus.Open, IncidentStatus.Analyzing, true)]
    [InlineData(IncidentStatus.Open, IncidentStatus.Resolved, true)]
    [InlineData(IncidentStatus.Analyzing, IncidentStatus.Mitigating, true)]
    [InlineData(IncidentStatus.Mitigating, IncidentStatus.Analyzing, false)]
    [InlineData(IncidentStatus.Mitigating, IncidentStatus.Mitigating, true)]
    [InlineData(IncidentStatus.Resolved, IncidentStatus.Open, false)]
    [InlineData(IncidentStatus.Resolved, IncidentStatus.Mitigating, false)]
    public void IncidentStatusRules_AllowsForwardMovesAndSameStatusOnly(IncidentStatus from, IncidentStatus to, bool allowed)
    {
        Assert.Equal(allowed, IncidentStatusRules.CanTransition(from, to));
    }
}
