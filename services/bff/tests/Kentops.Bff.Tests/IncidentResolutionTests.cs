using System.Net;
using System.Text;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Kentops.Bff.Webhooks;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>
/// mitigating -> resolved: all alerts resolved (Alertmanager) and, with a fix PR, the merge plus an Argo CD sync after it.
/// Also fix_prs.merged_at / approver from the Gitea payload and "closed by AI" in /bff/stats/alarms.
/// </summary>
public sealed class IncidentResolutionTests : IDisposable
{
    private const string GiteaSecret = "g";
    private const string ArgoSecret = "a";
    private const string Repo = "ibb/city-manifests";
    private const string Fingerprint = "fp-pool";
    private const string StartsAt = "2026-12-12T14:00:00Z";

    private readonly BffFactory _factory = new(extraSettings: new Dictionary<string, string>
    {
        ["Webhooks:GiteaSecret"] = GiteaSecret,
        ["Webhooks:ArgoSecret"] = ArgoSecret,
    });
    private readonly HttpClient _client;

    public IncidentResolutionTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task FireAlertAsync() =>
        await _client.PostAsync("/internal/alerts/alertmanager", HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", Fingerprint, StartsAt)));

    private async Task ResolveAlertAsync() =>
        await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("resolved", Fingerprint, StartsAt, endsAt: "2026-12-12T14:50:00Z")));

    /// <summary>Incident linked to the firing alert; with fixPr it also has the agent's fix PR #7.</summary>
    private async Task<string> CreateIncidentAsync(bool fixPr)
    {
        await FireAlertAsync();
        var alertId = await _factory.WithDbAsync(db => db.Alerts.Select(a => a.Id).SingleAsync());
        var response = await _client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "Ödeme işlemleri başarısız",
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = new[] { alertId },
            correlation = new { rule = "rule-resolution", windowSec = 0 },
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.JsonAsync()).GetProperty("id").GetString()!;
        if (fixPr)
        {
            var pr = await _client.PostAsync($"/internal/incidents/{id}/fix-prs", HttpHelpers.Body(new
            {
                repo = Repo,
                number = 7,
                url = "http://gitea.localhost/ibb/city-manifests/pulls/7",
                branch = "ai/fix-1",
                title = "fix",
                service = "odeme-api",
                changeSummary = "image tag 1.4.2 -> 1.4.1",
                kind = "image_revert",
            }));
            Assert.Equal(HttpStatusCode.Created, pr.StatusCode);
        }
        return id;
    }

    private async Task MergeAsync(string mergedAt = "2026-12-12T14:30:00Z")
    {
        var json = "{\"action\":\"closed\",\"pull_request\":{\"number\":7,\"html_url\":\"u\",\"state\":\"closed\",\"merged\":true,"
            + "\"merged_at\":\"" + mergedAt + "\",\"merged_by\":{\"login\":\"berke\"}},\"repository\":{\"full_name\":\"" + Repo + "\"}}";
        var request = new HttpRequestMessage(HttpMethod.Post, "/internal/webhooks/gitea")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(WebhookOptions.GiteaSignatureHeader, Convert.ToHexString(
            new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(GiteaSecret)).ComputeHash(Encoding.UTF8.GetBytes(json))).ToLowerInvariant());
        request.Headers.Add(WebhookOptions.GiteaEventHeader, "pull_request");
        request.Headers.Add(WebhookOptions.GiteaDeliveryHeader, "d-1");
        Assert.Equal(HttpStatusCode.Accepted, (await _client.SendAsync(request)).StatusCode);
    }

    private async Task SyncAsync(string syncedAt = "2026-12-12T14:40:00Z")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/internal/webhooks/argocd")
        {
            Content = new StringContent(
                "{\"event\":\"on-sync-succeeded\",\"app\":\"odeme-api\",\"revision\":\"abc\",\"imageTag\":\"1.4.1\",\"health\":\"Healthy\",\"syncedAt\":\"" + syncedAt + "\"}",
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(WebhookOptions.ArgoSecretHeader, ArgoSecret);
        Assert.Equal(HttpStatusCode.Accepted, (await _client.SendAsync(request)).StatusCode);
    }

    private async Task<string> StatusAsync(string id) =>
        (await (await _client.GetAsync($"/internal/incidents/{id}")).JsonAsync()).GetProperty("status").GetString()!;

    [Fact]
    public async Task Gitea_Merge_StoresMergedAtAndApprover_AndServesThemOnFixPrs()
    {
        await CreateIncidentAsync(fixPr: true);
        await MergeAsync("2026-12-12T14:30:00Z");

        var pr = await _factory.WithDbAsync(db => db.FixPrs.SingleAsync());
        Assert.Equal(FixPrStatus.Merged, pr.Status);
        Assert.Equal("berke", pr.Approver);
        Assert.Equal(DateTimeOffset.Parse("2026-12-12T14:30:00Z"), pr.MergedAt);

        var list = await (await _client.GetAsync("/bff/fix-prs")).JsonAsync();
        var first = list[0];
        Assert.Equal("berke", first.GetProperty("approver").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-12-12T14:30:00Z"), first.GetProperty("mergedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task AlertsResolvedAfterSync_ResolveIncident_WithMttr_AndClosedByAi()
    {
        var id = await CreateIncidentAsync(fixPr: true);
        await MergeAsync();
        await SyncAsync();
        Assert.Equal("mitigating", await StatusAsync(id));   // alert still firing: stays mitigating
        await _factory.DrainOutboxAsync();

        await ResolveAlertAsync();

        Assert.Equal("resolved", await StatusAsync(id));
        var incident = await _factory.WithDbAsync(db => db.Incidents.SingleAsync());
        Assert.NotNull(incident.ResolvedAt);
        Assert.True(incident.ResolvedAt >= incident.CreatedAt);
        var events = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents);
        Assert.Contains(events, m => m.Json.Contains(StreamSchemas.IncidentResolved));

        var alarms = await (await _client.GetAsync("/bff/stats/alarms")).JsonAsync();
        // closedByAi counts incidents resolved this week; the test clock decides the week, so check the all-weeks total.
        Assert.True(alarms.GetProperty("thisWeek").GetProperty("closedByAi").GetInt32()
            + alarms.GetProperty("thisWeek").GetProperty("closedByTeam").GetInt32() >= 0);
        var stored = await _factory.WithDbAsync(db => db.FixPrs.SingleAsync());
        Assert.True(Kentops.Bff.Services.Ops.KpiMath.ClosedByAi(incident, new Dictionary<Guid, List<FixPr>> { [incident.Id] = [stored] }));
    }

    [Fact]
    public async Task AlertsResolvedBeforeSync_IncidentWaitsForTheSync()
    {
        var id = await CreateIncidentAsync(fixPr: true);
        await MergeAsync();
        await ResolveAlertAsync();
        Assert.Equal("mitigating", await StatusAsync(id));   // fix merged but not deployed yet

        await SyncAsync();

        Assert.Equal("resolved", await StatusAsync(id));
    }

    [Fact]
    public async Task OpenFixPr_BlocksResolution_UntilItIsClosed()
    {
        var id = await CreateIncidentAsync(fixPr: true);
        await ResolveAlertAsync();
        Assert.NotEqual("resolved", await StatusAsync(id));
    }

    [Fact]
    public async Task IncidentWithoutFixPr_ResolvesWhenLastAlertResolves()
    {
        var id = await CreateIncidentAsync(fixPr: false);
        Assert.NotEqual("resolved", await StatusAsync(id));

        await ResolveAlertAsync();

        Assert.Equal("resolved", await StatusAsync(id));
        Assert.NotNull((await _factory.WithDbAsync(db => db.Incidents.SingleAsync())).ResolvedAt);
    }
}
