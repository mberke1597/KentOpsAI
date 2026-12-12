using System.Net;
using System.Text.Json;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>POST /internal/deployments and POST /internal/incidents/{id}/evidence (storage only, no events).</summary>
public sealed class DeploymentAndEvidenceTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public DeploymentAndEvidenceTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static object DeploymentBody(string imageTag = "1.4.2") => new
    {
        service = "odeme-api",
        imageTag,
        previousImageTag = "1.4.1",
        revision = "a1b2c3d",
        deployedAt = "2026-12-12T09:55:00Z",
        source = "chaos",
    };

    private async Task<string> CreateIncidentAsync()
    {
        var response = await _client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "Ödeme işlemleri başarısız",
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule = "rule-evidence", windowSec = 0 },
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("id").GetString()!;
    }

    private static object EvidenceItem(string evidenceId, string excerpt = "HikariPool-1 - Connection is not available", string kind = "log") => new
    {
        evidenceId,
        kind,
        source = "loki",
        query = "{service_name=\"odeme-api\"} | detected_level=~\"(?i)error\"",
        excerpt,
        piiMaskedCount = 0,
        ts = "2026-12-12T09:58:10Z",
    };

    private async Task<int> IncidentEventCountAsync() =>
        (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents).Count;

    [Fact]
    public async Task CreateDeployment_Returns201WithManualDefaultSourceWhenAbsent()
    {
        var body = new { service = "odeme-api", imageTag = "1.4.2", deployedAt = "2026-12-12T09:55:00Z" };

        var response = await _client.PostAsync("/internal/deployments", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var deployment = await response.JsonAsync();
        Assert.Equal("odeme-api", deployment.GetProperty("service").GetString());
        Assert.Equal("manual", deployment.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, deployment.GetProperty("previousImageTag").ValueKind);
    }

    [Fact]
    public async Task CreateDeployment_RepeatedIdempotencyKey_Returns200WithTheStoredRow()
    {
        using var first = new HttpRequestMessage(HttpMethod.Post, "/internal/deployments") { Content = HttpHelpers.Body(DeploymentBody()) };
        first.Headers.Add("X-Idempotency-Key", "deploy-1");
        using var second = new HttpRequestMessage(HttpMethod.Post, "/internal/deployments") { Content = HttpHelpers.Body(DeploymentBody("9.9.9")) };
        second.Headers.Add("X-Idempotency-Key", "deploy-1");

        var created = await (await _client.SendAsync(first)).JsonAsync();
        var repeated = await _client.SendAsync(second);

        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        var replay = await repeated.JsonAsync();
        Assert.Equal(created.GetProperty("id").GetString(), replay.GetProperty("id").GetString());
        Assert.Equal("1.4.2", replay.GetProperty("imageTag").GetString());
        Assert.Equal(1, await _factory.WithDbAsync(db => db.Deployments.CountAsync()));
    }

    [Fact]
    public async Task CreateDeployment_MissingRequiredFields_Returns400()
    {
        var response = await _client.PostAsync("/internal/deployments", HttpHelpers.Body(new { service = "odeme-api" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.JsonAsync()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("imageTag", out _));
        Assert.True(errors.TryGetProperty("deployedAt", out _));
    }

    [Fact]
    public async Task AddEvidence_StoresMaskedItems_Returns201AndPublishesNothing()
    {
        var incidentId = await CreateIncidentAsync();
        var before = await IncidentEventCountAsync();

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/evidence", HttpHelpers.Body(new[]
        {
            EvidenceItem("ev-1"),
            EvidenceItem("ev-2", kind: "infra_event"),
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var items = await response.JsonAsync();
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("ev-1", items[0].GetProperty("evidenceId").GetString());
        Assert.Equal("infra_event", items[1].GetProperty("kind").GetString());
        Assert.Equal(incidentId, items[0].GetProperty("incidentId").GetString());
        Assert.Equal(2, await _factory.WithDbAsync(db => db.EvidenceItems.CountAsync()));
        Assert.Equal(before, await IncidentEventCountAsync());
    }

    [Fact]
    public async Task AddEvidence_RepeatedEvidenceId_Returns409()
    {
        var incidentId = await CreateIncidentAsync();
        await _client.PostAsync($"/internal/incidents/{incidentId}/evidence", HttpHelpers.Body(new[] { EvidenceItem("ev-1") }));

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/evidence", HttpHelpers.Body(new[] { EvidenceItem("ev-1") }));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
        Assert.Equal(1, await _factory.WithDbAsync(db => db.EvidenceItems.CountAsync()));
    }

    [Fact]
    public async Task AddEvidence_ExcerptLongerThan4000Characters_Returns400()
    {
        var incidentId = await CreateIncidentAsync();

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/evidence",
            HttpHelpers.Body(new[] { EvidenceItem("ev-long", excerpt: new string('a', 4001)) }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.JsonAsync()).GetProperty("errors").TryGetProperty("items[0].excerpt", out _));
    }

    [Fact]
    public async Task AddEvidence_BodyLargerThan64Kb_Returns413()
    {
        var incidentId = await CreateIncidentAsync();
        var items = Enumerable.Range(0, 20).Select(i => EvidenceItem($"ev-{i}", excerpt: new string('x', 4000))).ToArray();

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/evidence", HttpHelpers.Body(items));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await _factory.WithDbAsync(db => db.EvidenceItems.CountAsync()));
    }

    [Fact]
    public async Task AddEvidence_RepeatedIdempotencyKey_Returns200WithStoredRows()
    {
        var incidentId = await CreateIncidentAsync();
        var batch = new[] { EvidenceItem("ev-1"), EvidenceItem("ev-2") };
        using var first = new HttpRequestMessage(HttpMethod.Post, $"/internal/incidents/{incidentId}/evidence") { Content = HttpHelpers.Body(batch) };
        first.Headers.Add("X-Idempotency-Key", "batch-1");
        using var second = new HttpRequestMessage(HttpMethod.Post, $"/internal/incidents/{incidentId}/evidence") { Content = HttpHelpers.Body(batch) };
        second.Headers.Add("X-Idempotency-Key", "batch-1");

        Assert.Equal(HttpStatusCode.Created, (await _client.SendAsync(first)).StatusCode);
        var repeated = await _client.SendAsync(second);

        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(2, (await repeated.JsonAsync()).GetArrayLength());
        Assert.Equal(2, await _factory.WithDbAsync(db => db.EvidenceItems.CountAsync()));
    }

    [Fact]
    public async Task AddEvidence_UnknownIncident_Returns404()
    {
        var response = await _client.PostAsync($"/internal/incidents/{Guid.NewGuid()}/evidence", HttpHelpers.Body(new[] { EvidenceItem("ev-1") }));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AddEvidence_EmptyArray_Returns400()
    {
        var incidentId = await CreateIncidentAsync();

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/evidence", HttpHelpers.Body(Array.Empty<object>()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
