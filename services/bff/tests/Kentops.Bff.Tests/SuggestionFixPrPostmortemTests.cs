using System.Net;
using System.Text.Json;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>POST /internal/incidents/{id}/suggestions, /fix-prs and /postmortem.</summary>
public sealed class SuggestionFixPrPostmortemTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public SuggestionFixPrPostmortemTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<string> CreateIncidentAsync()
    {
        var response = await _client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "Ödeme işlemleri başarısız",
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule = "rule-artifacts", windowSec = 0 },
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("id").GetString()!;
    }

    private static object SuggestionBody() => new
    {
        steps = new object[]
        {
            new { order = 1, titleTr = "Görüntü etiketini 1.4.1'e geri al", guard = "allowed" },
            new { order = 2, titleTr = "Havuz kullanımını izle" },
        },
        runbookIds = new[] { "odeme-db-pool-exhaustion" },
        similarSkillCards = new[] { new { id = "sc-odeme-db-pool", title = "Bağlantı sızıntısı", team = "odeme", score = 0.91 } },
    };

    private static object FixPrBody(int number = 7) => new
    {
        repo = "ibb/city-manifests",
        number,
        url = $"http://gitea.localhost/ibb/city-manifests/pulls/{number}",
        branch = "ai/fix-3f6b1d8e-image-revert",
        title = "[KentOps AI] odeme-api: image 1.4.2 -> 1.4.1 geri al (INC-0042)",
        service = "odeme-api",
        changeSummary = "image tag 1.4.2 -> 1.4.1",
        kind = "image_revert",
    };

    private async Task<int> IncidentEventCountAsync() =>
        (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents).Count;

    [Fact]
    public async Task AddSuggestions_Returns201_AndPublishesSuggestionReady()
    {
        var incidentId = await CreateIncidentAsync();

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/suggestions", HttpHelpers.Body(SuggestionBody()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var suggestion = await response.JsonAsync();
        Assert.Equal(2, suggestion.GetProperty("steps").GetArrayLength());
        Assert.Equal("allowed", suggestion.GetProperty("steps")[0].GetProperty("guard").GetString());
        Assert.Equal(JsonValueKind.Null, suggestion.GetProperty("steps")[1].GetProperty("guard").ValueKind);

        var message = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents)[^1];
        var payload = IncidentEvents.AssertValid(message, StreamSchemas.SuggestionReady);
        var block = payload.GetProperty("suggestion");
        Assert.Equal(suggestion.GetProperty("id").GetString(), block.GetProperty("suggestionId").GetString());
        Assert.Equal(2, block.GetProperty("stepCount").GetInt32());
        Assert.Equal("sc-odeme-db-pool", block.GetProperty("similarSkillCardIds")[0].GetString());
    }

    [Fact]
    public async Task AddSuggestions_InvalidGuard_Returns400()
    {
        var incidentId = await CreateIncidentAsync();
        var body = new { steps = new[] { new { order = 1, titleTr = "Geri al", guard = "maybe" } } };

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/suggestions", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.JsonAsync()).GetProperty("errors").TryGetProperty("steps[0].guard", out _));
    }

    [Fact]
    public async Task AddSuggestions_ScoreOutsideUnitRange_Returns400()
    {
        var incidentId = await CreateIncidentAsync();
        var body = new
        {
            steps = Array.Empty<object>(),
            similarSkillCards = new[] { new { id = "sc-1", team = "odeme", score = 1.5 } },
        };

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/suggestions", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AddSuggestions_RepeatedIdempotencyKey_Returns200AndPublishesNothing()
    {
        var incidentId = await CreateIncidentAsync();
        using var first = new HttpRequestMessage(HttpMethod.Post, $"/internal/incidents/{incidentId}/suggestions") { Content = HttpHelpers.Body(SuggestionBody()) };
        first.Headers.Add("X-Idempotency-Key", "sugg-1");
        using var second = new HttpRequestMessage(HttpMethod.Post, $"/internal/incidents/{incidentId}/suggestions") { Content = HttpHelpers.Body(SuggestionBody()) };
        second.Headers.Add("X-Idempotency-Key", "sugg-1");

        var created = await (await _client.SendAsync(first)).JsonAsync();
        var before = await IncidentEventCountAsync();
        var repeated = await _client.SendAsync(second);

        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(created.GetProperty("id").GetString(), (await repeated.JsonAsync()).GetProperty("id").GetString());
        Assert.Equal(before, await IncidentEventCountAsync());
        Assert.Equal(1, await _factory.WithDbAsync(db => db.Suggestions.CountAsync()));
    }

    [Fact]
    public async Task AddSuggestions_UnknownIncident_Returns404()
    {
        var response = await _client.PostAsync($"/internal/incidents/{Guid.NewGuid()}/suggestions", HttpHelpers.Body(SuggestionBody()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task RegisterFixPr_Returns201WithOpenStatus_AndPublishesFixPrOpenedWithWaitingState()
    {
        var incidentId = await CreateIncidentAsync();

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/fix-prs", HttpHelpers.Body(FixPrBody()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var fixPr = await response.JsonAsync();
        Assert.Equal("open", fixPr.GetProperty("status").GetString());
        Assert.Equal("image_revert", fixPr.GetProperty("kind").GetString());
        Assert.Equal(7, fixPr.GetProperty("number").GetInt32());

        var message = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents)[^1];
        var payload = IncidentEvents.AssertValid(message, StreamSchemas.FixPrOpened);
        Assert.Equal(7, payload.GetProperty("fixPr").GetProperty("number").GetInt32());
        Assert.Equal("waiting", payload.GetProperty("fixPr").GetProperty("state").GetString());
        Assert.Equal(1, await _factory.WithDbAsync(db => db.FixPrs.CountAsync(f => f.Status == FixPrStatus.Open)));
    }

    [Fact]
    public async Task RegisterFixPr_SameRepoAndNumber_Returns409()
    {
        var incidentId = await CreateIncidentAsync();
        await _client.PostAsync($"/internal/incidents/{incidentId}/fix-prs", HttpHelpers.Body(FixPrBody()));

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/fix-prs", HttpHelpers.Body(FixPrBody()));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(1, await _factory.WithDbAsync(db => db.FixPrs.CountAsync()));
    }

    [Fact]
    public async Task RegisterFixPr_UnknownKind_Returns400()
    {
        var incidentId = await CreateIncidentAsync();
        var body = new { repo = "ibb/city-manifests", number = 8, url = "http://gitea.localhost/x", branch = "ai/fix-x", changeSummary = "s", kind = "rollback" };

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/fix-prs", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RegisterFixPr_UnknownIncident_Returns404()
    {
        var response = await _client.PostAsync($"/internal/incidents/{Guid.NewGuid()}/fix-prs", HttpHelpers.Body(FixPrBody()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AddPostmortem_Returns201_AndPublishesNothing()
    {
        var incidentId = await CreateIncidentAsync();
        var before = await IncidentEventCountAsync();

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/postmortem",
            HttpHelpers.Body(new { markdown = "# INC-0001\n\nÖzet ...", agentRunId = (string?)null }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var postmortem = await response.JsonAsync();
        Assert.Equal("# INC-0001\n\nÖzet ...", postmortem.GetProperty("markdown").GetString());
        Assert.Equal(before, await IncidentEventCountAsync());
    }

    [Fact]
    public async Task AddPostmortem_EmptyMarkdown_Returns400()
    {
        var incidentId = await CreateIncidentAsync();

        var response = await _client.PostAsync($"/internal/incidents/{incidentId}/postmortem", HttpHelpers.Body(new { markdown = " " }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AddPostmortem_UnknownIncident_Returns404()
    {
        var response = await _client.PostAsync($"/internal/incidents/{Guid.NewGuid()}/postmortem", HttpHelpers.Body(new { markdown = "x" }));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
