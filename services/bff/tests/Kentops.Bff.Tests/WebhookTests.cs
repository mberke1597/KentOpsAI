using System.Net;
using System.Security.Cryptography;
using System.Text;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Services;
using Kentops.Bff.Tests.Support;
using Kentops.Bff.Webhooks;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>POST /internal/webhooks/gitea and /internal/webhooks/argocd (secrets, replays, merged and sync flows).</summary>
public sealed class WebhookTests : IDisposable
{
    private const string GiteaSecret = "test-gitea-secret";
    private const string ArgoSecret = "test-argo-secret";
    private const string GiteaPath = "/internal/webhooks/gitea";
    private const string ArgoPath = "/internal/webhooks/argocd";
    private const string Repo = "ibb/city-manifests";

    private readonly BffFactory _factory = new(
        extraSettings: new Dictionary<string, string>
        {
            ["Webhooks:GiteaSecret"] = GiteaSecret,
            ["Webhooks:ArgoSecret"] = ArgoSecret,
        });
    private readonly HttpClient _client;
    private int _seenIncidentEvents;

    public WebhookTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private static string PullRequestJson(string action, int number = 7, bool merged = false, string? mergedBy = "berke", string repo = Repo) =>
        "{\"action\":\"" + action + "\",\"pull_request\":{\"number\":" + number
        + ",\"html_url\":\"http://gitea.localhost/" + repo + "/pulls/" + number + "\",\"state\":\""
        + (action == "closed" ? "closed" : "open") + "\",\"merged\":" + (merged ? "true" : "false")
        + ",\"merged_by\":" + (mergedBy is null ? "null" : "{\"login\":\"" + mergedBy + "\"}")
        + "},\"repository\":{\"full_name\":\"" + repo + "\"}}";

    private static string Sign(string secret, string json)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }

    private async Task<HttpResponseMessage> PostGiteaAsync(string json, string? signature, string eventName = "pull_request", string delivery = "delivery-1")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, GiteaPath)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (signature is not null)
        {
            request.Headers.Add(WebhookOptions.GiteaSignatureHeader, signature);
        }
        request.Headers.Add(WebhookOptions.GiteaEventHeader, eventName);
        request.Headers.Add(WebhookOptions.GiteaDeliveryHeader, delivery);
        return await _client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PostGiteaSignedAsync(string json, string secret = GiteaSecret) =>
        await PostGiteaAsync(json, Sign(secret, json));

    private async Task<HttpResponseMessage> PostArgoAsync(string json, string? secret = ArgoSecret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, ArgoPath)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (secret is not null)
        {
            request.Headers.Add(WebhookOptions.ArgoSecretHeader, secret);
        }
        return await _client.SendAsync(request);
    }

    private static string ArgoJson(string @event, string revision = "a1b2c3d", string imageTag = "1.4.1", string syncedAt = "2026-12-12T14:38:00Z") =>
        "{\"event\":\"" + @event + "\",\"app\":\"odeme-api\",\"revision\":\"" + revision + "\",\"imageTag\":\"" + imageTag
        + "\",\"health\":\"Healthy\",\"syncedAt\":\"" + syncedAt + "\"}";

    private async Task<string> CreateIncidentAsync()
    {
        var response = await _client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "Ödeme işlemleri başarısız",
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule = "rule-webhooks", windowSec = 0 },
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("id").GetString()!;
    }

    /// <summary>Incident plus the fix PR the agent registered (repo ibb/city-manifests, number 7, service odeme-api).</summary>
    private async Task<string> CreateIncidentWithFixPrAsync()
    {
        var incidentId = await CreateIncidentAsync();
        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/fix-prs", HttpHelpers.Body(new
        {
            repo = Repo,
            number = 7,
            url = "http://gitea.localhost/ibb/city-manifests/pulls/7",
            branch = "ai/fix-3f6b1d8e-image-revert",
            title = "[KentOps AI] odeme-api: image 1.4.2 -> 1.4.1 geri al (INC-0042)",
            service = "odeme-api",
            changeSummary = "image tag 1.4.2 -> 1.4.1",
            kind = "image_revert",
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return incidentId;
    }

    private async Task<string> IncidentStatusAsync(string incidentId)
    {
        var response = await _client.GetAsync($"/internal/incidents/{incidentId}");
        return (await response.JsonAsync()).GetProperty("status").GetString()!;
    }

    /// <summary>Incident events published since the previous call (the fake publisher keeps every message).</summary>
    private async Task<IReadOnlyList<PublishedMessage>> IncidentEventsAsync()
    {
        var all = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents);
        var fresh = all.Skip(_seenIncidentEvents).ToList();
        _seenIncidentEvents = all.Count;
        return fresh;
    }

    // ---- Gitea: signature ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Gitea_InvalidSignature_Returns401_AndChangesNothing()
    {
        await CreateIncidentWithFixPrAsync();
        await IncidentEventsAsync();

        var json = PullRequestJson("closed", merged: true);
        var response = await PostGiteaSignedAsync(json, secret: "wrong-secret");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await IncidentEventsAsync());
        Assert.Equal(FixPrStatus.Open, await _factory.WithDbAsync(db => db.FixPrs.Select(f => f.Status).SingleAsync()));
    }

    [Fact]
    public async Task Gitea_MissingSignatureHeader_Returns401()
    {
        var response = await PostGiteaAsync(PullRequestJson("closed", merged: true), signature: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Gitea_SignatureOverDifferentBody_Returns401()
    {
        var signed = PullRequestJson("opened");
        var response = await PostGiteaAsync(PullRequestJson("closed", merged: true), Sign(GiteaSecret, signed));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Gitea_NotConfiguredInProduction_Returns503()
    {
        using var production = new BffFactory(environment: "Production");
        using var client = production.CreateClient();

        var response = await client.PostAsync(GiteaPath, new StringContent(PullRequestJson("closed", merged: true), Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.JsonAsync();
        Assert.Contains("Webhooks__GiteaSecret", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Gitea_NotConfiguredInDevelopment_AcceptsUnsignedDelivery()
    {
        using var development = new BffFactory();
        using var client = development.CreateClient();
        var created = await client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "Ödeme işlemleri başarısız",
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule = "rule-webhooks", windowSec = 0 },
        }));
        var incidentId = (await created.JsonAsync()).GetProperty("id").GetString();
        await client.PostAsync($"/internal/incidents/{incidentId}/fix-prs", HttpHelpers.Body(new
        {
            repo = Repo, number = 7, url = "http://gitea.localhost/ibb/city-manifests/pulls/7",
            branch = "ai/fix-3f6b1d8e-image-revert", changeSummary = "image tag", kind = "image_revert",
        }));

        var request = new HttpRequestMessage(HttpMethod.Post, GiteaPath)
        {
            Content = new StringContent(PullRequestJson("closed", merged: true), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(WebhookOptions.GiteaEventHeader, "pull_request");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("merged", (await response.JsonAsync()).GetProperty("outcome").GetString());
    }

    // ---- Gitea: state changes ------------------------------------------------------------------------------------

    [Fact]
    public async Task Gitea_MergedPullRequest_EndToEnd_UpdatesFixPr_MovesIncident_AndPublishesValidEvent()
    {
        var incidentId = await CreateIncidentWithFixPrAsync();
        await IncidentEventsAsync();

        var response = await PostGiteaSignedAsync(PullRequestJson("closed", merged: true, mergedBy: "berke"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("merged", (await response.JsonAsync()).GetProperty("outcome").GetString());

        var fix = await _factory.WithDbAsync(db => db.FixPrs.SingleAsync(f => f.Number == 7));
        Assert.Equal(FixPrStatus.Merged, fix.Status);
        Assert.Equal(_factory.Clock.GetUtcNow(), fix.UpdatedAt);
        Assert.Equal("mitigating", await IncidentStatusAsync(incidentId));

        var message = Assert.Single(await IncidentEventsAsync());
        var payload = IncidentEvents.AssertValid(message, StreamSchemas.FixPrMerged);
        Assert.Equal("mitigating", payload.GetProperty("status").GetString());
        Assert.Equal(7, payload.GetProperty("fixPr").GetProperty("number").GetInt32());
        Assert.Equal("merged", payload.GetProperty("fixPr").GetProperty("state").GetString());
        Assert.Equal("berke", payload.GetProperty("fixPr").GetProperty("approver").GetString());
    }

    [Fact]
    public async Task Gitea_MergeReplay_PublishesNoSecondEvent()
    {
        await CreateIncidentWithFixPrAsync();
        await IncidentEventsAsync();
        var json = PullRequestJson("closed", merged: true);

        var first = await PostGiteaSignedAsync(json);
        var second = await PostGiteaSignedAsync(json);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal("unchanged", (await second.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Single(await IncidentEventsAsync());
    }

    [Fact]
    public async Task Gitea_UnknownPullRequest_Returns202_Ignored_AndWritesNothing()
    {
        await CreateIncidentWithFixPrAsync();
        await IncidentEventsAsync();

        var response = await PostGiteaSignedAsync(PullRequestJson("closed", number: 99, merged: true));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.JsonAsync();
        Assert.Equal("ignored", body.GetProperty("outcome").GetString());
        Assert.Equal("unknown_pr", body.GetProperty("reason").GetString());
        Assert.Empty(await IncidentEventsAsync());
    }

    [Fact]
    public async Task Gitea_OtherRepository_IsIgnored()
    {
        await CreateIncidentWithFixPrAsync();
        await IncidentEventsAsync();

        var response = await PostGiteaSignedAsync(PullRequestJson("closed", merged: true, repo: "ibb/other"));

        Assert.Equal("other_repository", (await response.JsonAsync()).GetProperty("reason").GetString());
        Assert.Empty(await IncidentEventsAsync());
    }

    [Fact]
    public async Task Gitea_ClosedWithoutMerge_SetsClosed_AndPublishesNothing()
    {
        var incidentId = await CreateIncidentWithFixPrAsync();
        await IncidentEventsAsync();

        var response = await PostGiteaSignedAsync(PullRequestJson("closed", merged: false, mergedBy: null));

        Assert.Equal("closed", (await response.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Equal(FixPrStatus.Closed, await _factory.WithDbAsync(db => db.FixPrs.Select(f => f.Status).SingleAsync()));
        Assert.Equal("open", await IncidentStatusAsync(incidentId));
        Assert.Empty(await IncidentEventsAsync());
    }

    [Fact]
    public async Task Gitea_Reopened_RestoresClosedFixPr_ToOpen()
    {
        await CreateIncidentWithFixPrAsync();
        await PostGiteaSignedAsync(PullRequestJson("closed", merged: false, mergedBy: null));

        var response = await PostGiteaSignedAsync(PullRequestJson("reopened"));

        Assert.Equal("reopened", (await response.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Equal(FixPrStatus.Open, await _factory.WithDbAsync(db => db.FixPrs.Select(f => f.Status).SingleAsync()));
    }

    [Fact]
    public async Task Gitea_UnsupportedEvent_IsAcceptedAndIgnored()
    {
        var json = "{\"zen\":\"ping\"}";

        var response = await PostGiteaAsync(json, Sign(GiteaSecret, json), eventName: "ping");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("unsupported_event", (await response.JsonAsync()).GetProperty("reason").GetString());
    }

    // ---- Argo CD ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Argo_WrongSecret_Returns401()
    {
        var response = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded), secret: "nope");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await _factory.WithDbAsync(db => db.Deployments.ToListAsync()));
    }

    [Fact]
    public async Task Argo_MissingSecret_Returns401()
    {
        var response = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded), secret: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Argo_NotConfiguredInProduction_Returns503()
    {
        using var production = new BffFactory(environment: "Production");
        using var client = production.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, ArgoPath)
        {
            Content = new StringContent(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded), Encoding.UTF8, "application/json"),
        };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Argo_SyncAfterMerge_RecordsDeployment_AndPublishesValidSyncCompleted()
    {
        var incidentId = await CreateIncidentWithFixPrAsync();
        await PostGiteaSignedAsync(PullRequestJson("closed", merged: true));
        await _client.PostAsync("/internal/deployments", HttpHelpers.Body(new
        {
            service = "odeme-api",
            imageTag = "1.4.2",
            deployedAt = "2026-12-12T14:30:00Z",
            source = "chaos",
        }));
        await IncidentEventsAsync();

        var response = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("synced", (await response.JsonAsync()).GetProperty("outcome").GetString());

        var deployment = await _factory.WithDbAsync(db => db.Deployments
            .SingleAsync(d => d.Service == "odeme-api" && d.Source == DeploymentSource.Argocd));
        Assert.Equal("1.4.1", deployment.ImageTag);
        Assert.Equal("1.4.2", deployment.PreviousImageTag);
        Assert.Equal("a1b2c3d", deployment.Revision);
        Assert.Equal(DateTimeOffset.Parse("2026-12-12T14:38:00Z"), deployment.DeployedAt);

        var message = Assert.Single(await IncidentEventsAsync());
        var payload = IncidentEvents.AssertValid(message, StreamSchemas.SyncCompleted);
        Assert.Equal("odeme-api", payload.GetProperty("sync").GetProperty("app").GetString());
        Assert.Equal("a1b2c3d", payload.GetProperty("sync").GetProperty("revision").GetString());
        // No linked alerts: the incident stays mitigating.
        Assert.Equal("mitigating", payload.GetProperty("status").GetString());
        Assert.Equal("mitigating", await IncidentStatusAsync(incidentId));
    }

    [Fact]
    public async Task Argo_SyncAfterMerge_ResolvesIncident_WhenAllLinkedAlertsAreResolved()
    {
        var incidentId = await CreateIncidentWithFixPrAsync();
        await PostGiteaSignedAsync(PullRequestJson("closed", merged: true));
        await _factory.WithDbAsync(async db =>
        {
            var alert = new Alert
            {
                Id = Guid.NewGuid(),
                Fingerprint = "fp-odeme-pool",
                Status = AlertStatus.Resolved,
                Alertname = "OdemeDbPoolSaturation",
                Service = "odeme-api",
                Team = "odeme",
                Severity = Severity.Critical,
                StartsAt = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero),
                EndsAt = new DateTimeOffset(2026, 12, 12, 14, 39, 0, TimeSpan.Zero),
                Labels = new Dictionary<string, string>(),
                Annotations = new Dictionary<string, string>(),
                ReceivedAt = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero),
            };
            db.Alerts.Add(alert);
            db.IncidentAlerts.Add(new IncidentAlert { IncidentId = Guid.Parse(incidentId), AlertId = alert.Id });
            await db.SaveChangesAsync();
            return 0;
        });
        await IncidentEventsAsync();

        var response = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded));

        Assert.Equal("incident_resolved", (await response.JsonAsync()).GetProperty("reason").GetString());
        Assert.Equal("resolved", await IncidentStatusAsync(incidentId));
        var events = await IncidentEventsAsync();
        Assert.Equal(2, events.Count);
        IncidentEvents.AssertValid(events[0], StreamSchemas.SyncCompleted);
        var resolved = IncidentEvents.AssertValid(events[1], StreamSchemas.IncidentResolved);
        Assert.Equal("resolved", resolved.GetProperty("status").GetString());
        Assert.NotNull(await _factory.WithDbAsync(db => db.Incidents.Select(i => i.ResolvedAt).SingleAsync()));
    }

    [Fact]
    public async Task Argo_ReplayOfSameSync_IsDuplicate_AndPublishesNothingTwice()
    {
        await CreateIncidentWithFixPrAsync();
        await PostGiteaSignedAsync(PullRequestJson("closed", merged: true));
        await IncidentEventsAsync();

        // Argo CD sends on-deployed and on-sync-succeeded for the same sync.
        var deployed = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnDeployed));
        var succeeded = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded));
        var replay = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded));

        Assert.Equal("synced", (await deployed.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Equal("duplicate", (await succeeded.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Equal("duplicate", (await replay.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Equal(1, await _factory.WithDbAsync(db => db.Deployments.CountAsync(d => d.Source == DeploymentSource.Argocd)));
        Assert.Single(await IncidentEventsAsync());
    }

    [Fact]
    public async Task Argo_SyncWithoutMergedFix_RecordsDeploymentOnly()
    {
        await CreateIncidentAsync();
        await IncidentEventsAsync();

        var response = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded));

        Assert.Equal("recorded", (await response.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Equal(1, await _factory.WithDbAsync(db => db.Deployments.CountAsync(d => d.Source == DeploymentSource.Argocd)));
        Assert.Empty(await IncidentEventsAsync());
    }

    [Fact]
    public async Task Argo_SecondSyncAfterOneMerge_PublishesSyncCompletedOnlyOnce()
    {
        await CreateIncidentWithFixPrAsync();
        await PostGiteaSignedAsync(PullRequestJson("closed", merged: true));
        await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded, revision: "a1b2c3d", syncedAt: "2026-12-12T14:38:00Z"));
        await IncidentEventsAsync();

        var later = await PostArgoAsync(ArgoJson(ArgoCdWebhookService.OnSyncSucceeded, revision: "e5f6a7b", imageTag: "1.4.3", syncedAt: "2026-12-12T15:00:00Z"));

        var body = await later.JsonAsync();
        Assert.Equal("recorded", body.GetProperty("outcome").GetString());
        Assert.Equal("sync_already_recorded", body.GetProperty("reason").GetString());
        Assert.Empty(await IncidentEventsAsync());
    }

    [Fact]
    public async Task Argo_UnknownEvent_Returns400()
    {
        var response = await PostArgoAsync(ArgoJson("on-something-else"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Argo_HealthDegraded_IsIgnored()
    {
        var response = await PostArgoAsync(ArgoJson("on-health-degraded"));

        Assert.Equal("not_handled", (await response.JsonAsync()).GetProperty("reason").GetString());
        Assert.Empty(await _factory.WithDbAsync(db => db.Deployments.ToListAsync()));
    }
}
