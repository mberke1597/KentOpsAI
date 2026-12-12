using System.Net;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Idempotent POST /internal/incidents (dedupe key) and no-op POST /internal/incidents/{id}/alerts.</summary>
public sealed class IdempotencyTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public IdempotencyTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<Guid> FiringAlertAsync(string fingerprint)
    {
        await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", fingerprint, "2026-12-12T14:33:00Z")));
        return await _factory.WithDbAsync(db => db.Alerts.Where(a => a.Fingerprint == fingerprint).Select(a => a.Id).SingleAsync());
    }

    private static object Body(IEnumerable<Guid> alertIds, string title = "idempotent", string rule = "same-service-window", int windowSec = 60) => new
    {
        title,
        team = "odeme",
        services = new[] { "odeme-api" },
        alertIds = alertIds.ToArray(),
        correlation = new { rule, windowSec },
    };

    private async Task<HttpResponseMessage> PostCreateAsync(object body, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/incidents") { Content = HttpHelpers.Body(body) };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("X-Idempotency-Key", idempotencyKey);
        }
        return await _client.SendAsync(request);
    }

    private async Task<int> IncidentEventCountAsync(string type)
    {
        var published = await _factory.DrainOutboxAsync();
        return published.On(StreamNames.IncidentsEvents).Count(m => m.Root.GetProperty("type").GetString() == type);
    }

    [Fact]
    public async Task RepeatedIdempotencyKey_Returns200WithTheSameIncident_AndPublishesOnlyOnce()
    {
        var first = await PostCreateAsync(Body([]), "k-1");
        var second = await PostCreateAsync(Body([], title: "other title, same key"), "k-1");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var firstId = (await first.JsonAsync()).GetProperty("id").GetString();
        var secondBody = await second.JsonAsync();
        Assert.Equal(firstId, secondBody.GetProperty("id").GetString());
        Assert.Equal("idempotent", secondBody.GetProperty("title").GetString());

        Assert.Equal(1, await _factory.WithDbAsync(db => db.Incidents.CountAsync()));
        Assert.Equal(1, await IncidentEventCountAsync(StreamSchemas.IncidentCreated));
        var stored = await _factory.WithDbAsync(db => db.Incidents.SingleAsync());
        Assert.Equal("key:k-1", stored.DedupeKey);
    }

    [Fact]
    public async Task WithoutHeader_SameAlertsRuleAndWindow_ReturnsTheExistingIncident()
    {
        var alertId = await FiringAlertAsync("fp-idem-1");

        var first = await PostCreateAsync(Body([alertId]));
        var second = await PostCreateAsync(Body([alertId]));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal((await first.JsonAsync()).GetProperty("id").GetString(), (await second.JsonAsync()).GetProperty("id").GetString());
        Assert.Equal(1, await IncidentEventCountAsync(StreamSchemas.IncidentCreated));
        var stored = await _factory.WithDbAsync(db => db.Incidents.SingleAsync());
        Assert.StartsWith("auto:", stored.DedupeKey);
    }

    [Fact]
    public async Task WithoutHeader_SameBodyInTheSameWindowBucket_IsDeduplicated_AndNextBucketCreatesANewIncident()
    {
        var first = await PostCreateAsync(Body([], windowSec: 60));
        _factory.Clock.Advance(TimeSpan.FromSeconds(30));
        var sameBucket = await PostCreateAsync(Body([], windowSec: 60));
        _factory.Clock.Advance(TimeSpan.FromSeconds(30));
        var nextBucket = await PostCreateAsync(Body([], windowSec: 60));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, sameBucket.StatusCode);
        Assert.Equal(HttpStatusCode.Created, nextBucket.StatusCode);
        Assert.Equal(2, await _factory.WithDbAsync(db => db.Incidents.CountAsync()));
    }

    [Fact]
    public async Task WithoutHeader_DifferentRule_CreatesANewIncident()
    {
        await PostCreateAsync(Body([], rule: "rule-a"));
        var other = await PostCreateAsync(Body([], rule: "rule-b"));

        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
    }

    [Fact]
    public async Task ConcurrentDuplicateCreation_CreatesOneIncidentAndOneEvent()
    {
        var body = Body([]);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PostCreateAsync(body, "race-key")));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var ids = new HashSet<string?>();
        foreach (var response in responses)
        {
            ids.Add((await response.JsonAsync()).GetProperty("id").GetString());
        }
        Assert.Single(ids);

        Assert.Equal(1, await _factory.WithDbAsync(db => db.Incidents.CountAsync()));
        Assert.Equal(1, await IncidentEventCountAsync(StreamSchemas.IncidentCreated));
    }

    [Fact]
    public async Task AddingAnAlreadyLinkedAlert_IsANoOp_AndPublishesNothing()
    {
        var alertId = await FiringAlertAsync("fp-idem-2");
        var incident = await (await PostCreateAsync(Body([alertId]))).JsonAsync();
        var id = incident.GetProperty("id").GetString();

        var response = await _client.PostAsync($"/internal/incidents/{id}/alerts", HttpHelpers.Body(new { alertIds = new[] { alertId } }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, (await response.JsonAsync()).GetProperty("alertIds").GetArrayLength());
        Assert.Equal(0, await IncidentEventCountAsync(StreamSchemas.IncidentUpdated));
        Assert.Equal(1, await _factory.WithDbAsync(db => db.IncidentAlerts.CountAsync()));
    }

    [Fact]
    public async Task AddingANewAlert_PublishesIncidentUpdatedOnce_AndRepeatingItIsANoOp()
    {
        var first = await FiringAlertAsync("fp-idem-3");
        var second = await FiringAlertAsync("fp-idem-4");
        var incident = await (await PostCreateAsync(Body([first]))).JsonAsync();
        var id = incident.GetProperty("id").GetString();

        await _client.PostAsync($"/internal/incidents/{id}/alerts", HttpHelpers.Body(new { alertIds = new[] { second } }));
        await _client.PostAsync($"/internal/incidents/{id}/alerts", HttpHelpers.Body(new { alertIds = new[] { second } }));

        Assert.Equal(1, await IncidentEventCountAsync(StreamSchemas.IncidentUpdated));
        Assert.Equal(2, await _factory.WithDbAsync(db => db.IncidentAlerts.CountAsync()));
    }
}
