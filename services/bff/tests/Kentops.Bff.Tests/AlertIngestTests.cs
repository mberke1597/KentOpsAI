using System.Net;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Alertmanager ingest: normalization, dedupe on (fingerprint, startsAt), resolved updates, validation.</summary>
public sealed class AlertIngestTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public AlertIngestTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private const string Fingerprint = "a1b2c3d4e5f60718";
    private const string StartsAt = "2026-12-12T14:33:00Z";

    [Fact]
    public async Task FiringAlert_IsStoredNormalizedAndPublishedAsAlertFiring()
    {
        var response = await _client.PostAsync(
            "/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", Fingerprint, StartsAt)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, (await response.JsonAsync()).GetProperty("accepted").GetInt32());

        var message = Assert.Single((await _factory.DrainOutboxAsync()).On(StreamNames.AlertsIn));
        var envelope = message.Root;
        Assert.Equal("kentops.alert.v1", envelope.GetProperty("schema").GetString());
        Assert.Equal("alert.firing", envelope.GetProperty("type").GetString());
        Assert.Null(ContractFiles.ValidationError("streams-envelope.json", envelope));
        Assert.Null(ContractFiles.ValidationError("alert.v1.json", envelope.GetProperty("payload")));

        var payload = envelope.GetProperty("payload");
        Assert.Equal("firing", payload.GetProperty("status").GetString());
        Assert.Equal("odeme-api", payload.GetProperty("service").GetString());
        Assert.Equal("odeme", payload.GetProperty("team").GetString());
        Assert.Equal("critical", payload.GetProperty("severity").GetString());
        Assert.Equal("OdemeDbPoolSaturation", payload.GetProperty("alertname").GetString());
        Assert.Equal("Ödeme API veritabanı bağlantı havuzu doldu", payload.GetProperty("annotations").GetProperty("summary").GetString());
        Assert.Equal("api", payload.GetProperty("labels").GetProperty("service_type").GetString());

        var stored = await _factory.WithDbAsync(db => db.Alerts.SingleAsync());
        Assert.Equal(payload.GetProperty("alertId").GetString(), stored.Id.ToString());
        Assert.Null(stored.EndsAt);
    }

    [Fact]
    public async Task RepeatedFiringAlert_IsNotStoredOrPublishedAgain()
    {
        var body = HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", Fingerprint, StartsAt));
        await _client.PostAsync("/internal/alerts/alertmanager", body);
        var second = await _client.PostAsync("/internal/alerts/alertmanager", HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", Fingerprint, StartsAt)));

        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Single((await _factory.DrainOutboxAsync()).On(StreamNames.AlertsIn));
        Assert.Equal(1, await _factory.WithDbAsync(db => db.Alerts.CountAsync()));
    }

    [Fact]
    public async Task ResolvedAlert_UpdatesStoredRowAndPublishesResolvedWithSameAlertId()
    {
        await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", Fingerprint, StartsAt)));
        var firing = (await _factory.DrainOutboxAsync()).On(StreamNames.AlertsIn).Single().Root.GetProperty("payload");

        var response = await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("resolved", Fingerprint, StartsAt, endsAt: "2026-12-12T14:50:00Z")));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var resolved = (await _factory.DrainOutboxAsync()).On(StreamNames.AlertsIn)[1].Root;
        Assert.Equal("alert.resolved", resolved.GetProperty("type").GetString());
        Assert.Null(ContractFiles.ValidationError("alert.v1.json", resolved.GetProperty("payload")));
        Assert.Equal(firing.GetProperty("alertId").GetString(), resolved.GetProperty("payload").GetProperty("alertId").GetString());
        Assert.Equal("resolved", resolved.GetProperty("payload").GetProperty("status").GetString());

        var stored = await _factory.WithDbAsync(db => db.Alerts.SingleAsync());
        Assert.Equal(AlertStatus.Resolved, stored.Status);
        Assert.NotNull(stored.EndsAt);
        Assert.Equal(1, await _factory.WithDbAsync(db => db.Alerts.CountAsync()));
    }

    [Fact]
    public async Task ResolvedAlertReceivedTwice_IsNotPublishedTwice()
    {
        await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", Fingerprint, StartsAt)));
        var resolvedBody = HttpHelpers.AlertmanagerBody("resolved", Fingerprint, StartsAt, endsAt: "2026-12-12T14:50:00Z");
        await _client.PostAsync("/internal/alerts/alertmanager", HttpHelpers.Body(resolvedBody));
        await _client.PostAsync("/internal/alerts/alertmanager", HttpHelpers.Body(resolvedBody));

        Assert.Equal(2, (await _factory.DrainOutboxAsync()).On(StreamNames.AlertsIn).Count);
    }

    [Fact]
    public async Task ResolvedAlertWithoutFiringRow_IsStoredAndPublishedAsResolved()
    {
        var response = await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("resolved", Fingerprint, StartsAt, endsAt: "2026-12-12T14:50:00Z")));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var message = Assert.Single((await _factory.DrainOutboxAsync()).On(StreamNames.AlertsIn));
        Assert.Equal("alert.resolved", message.Root.GetProperty("type").GetString());
    }

    [Fact]
    public async Task MissingTeamLabel_Returns400ProblemJson_AndNothingIsPublished()
    {
        var body = new
        {
            version = "4",
            status = "firing",
            alerts = new object[]
            {
                new
                {
                    status = "firing",
                    labels = new Dictionary<string, string> { ["alertname"] = "X", ["service"] = "odeme-api", ["severity"] = "critical" },
                    startsAt = StartsAt,
                    fingerprint = Fingerprint,
                },
            },
        };

        var response = await _client.PostAsync("/internal/alerts/alertmanager", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
        var problem = await response.JsonAsync();
        Assert.True(problem.GetProperty("errors").TryGetProperty("alerts[0].labels.team", out _));
        Assert.Empty((await _factory.DrainOutboxAsync()).All);
    }

    [Fact]
    public async Task UnknownSeverityLabel_Returns400()
    {
        var response = await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", Fingerprint, StartsAt, severity: "page")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty((await _factory.DrainOutboxAsync()).All);
    }

    [Fact]
    public async Task AlertmanagerWebhook_DoesNotRequireInternalToken_EvenWhenOneIsConfigured()
    {
        using var secured = new BffFactory("s3cret-token");
        using var client = secured.CreateClient();

        var response = await client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", Fingerprint, StartsAt)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }
}
