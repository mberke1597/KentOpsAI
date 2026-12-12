using System.Net;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>POST /internal/chat/{sessionId}/messages and POST /internal/agent-runs.</summary>
public sealed class ChatAndAgentRunTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public ChatAndAgentRunTests()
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
            correlation = new { rule = "rule-chat", windowSec = 0 },
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("id").GetString()!;
    }

    /// <summary>Chat sessions have no /internal endpoint yet (the operator surface creates them), so tests seed them.</summary>
    private Task SeedSessionAsync(string sessionId, Guid? incidentId) => _factory.WithDbAsync(async db =>
    {
        db.ChatSessions.Add(new ChatSession { Id = sessionId, IncidentId = incidentId, Team = "odeme", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return 0;
    });

    private static object ChatBody(string? incidentId = null) => new
    {
        text = "Havuz kullanımı %100.",
        model = "qwen2.5:7b",
        tokens = 420,
        latencyMs = 5200,
        incidentId,
    };

    private async Task<int> IncidentEventCountAsync() =>
        (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents).Count;

    [Fact]
    public async Task ChatAnswer_ForSessionWithIncident_Returns201_AndPublishesChatMessage()
    {
        var incidentId = await CreateIncidentAsync();
        await SeedSessionAsync("sess-1", Guid.Parse(incidentId));

        var response = await _client.PostAsync("/internal/chat/sess-1/messages", HttpHelpers.Body(ChatBody()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var message = await response.JsonAsync();
        Assert.Equal("assistant", message.GetProperty("role").GetString());
        Assert.Equal(incidentId, message.GetProperty("incidentId").GetString());

        var envelope = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents)[^1];
        var payload = IncidentEvents.AssertValid(envelope, StreamSchemas.ChatMessage);
        var block = payload.GetProperty("chatMessage");
        Assert.Equal("sess-1", block.GetProperty("sessionId").GetString());
        Assert.Equal(message.GetProperty("id").GetString(), block.GetProperty("messageId").GetString());
        Assert.Equal("Havuz kullanımı %100.", block.GetProperty("text").GetString());
        Assert.Equal(420, block.GetProperty("tokens").GetInt32());
        Assert.Equal(1, await _factory.WithDbAsync(db => db.ChatMessages.CountAsync()));
    }

    [Fact]
    public async Task ChatAnswer_ForSessionWithoutIncident_Returns201_AndPublishesNothing()
    {
        await SeedSessionAsync("sess-free", null);
        var before = await IncidentEventCountAsync();

        var response = await _client.PostAsync("/internal/chat/sess-free/messages", HttpHelpers.Body(ChatBody()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(before, await IncidentEventCountAsync());
    }

    [Fact]
    public async Task ChatAnswer_IncidentIdInBody_LinksTheMessageToThatIncident()
    {
        var incidentId = await CreateIncidentAsync();
        await SeedSessionAsync("sess-2", null);

        var response = await _client.PostAsync("/internal/chat/sess-2/messages", HttpHelpers.Body(ChatBody(incidentId)));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(incidentId, (await response.JsonAsync()).GetProperty("incidentId").GetString());
        var message = (await _factory.DrainOutboxAsync()).On(StreamNames.IncidentsEvents)[^1];
        IncidentEvents.AssertValid(message, StreamSchemas.ChatMessage);
    }

    [Fact]
    public async Task ChatAnswer_UnknownSession_Returns404()
    {
        var response = await _client.PostAsync("/internal/chat/no-such-session/messages", HttpHelpers.Body(ChatBody()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ChatAnswer_UnknownIncidentInBody_Returns422()
    {
        await SeedSessionAsync("sess-3", null);

        var response = await _client.PostAsync("/internal/chat/sess-3/messages", HttpHelpers.Body(ChatBody(Guid.NewGuid().ToString())));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, await _factory.WithDbAsync(db => db.ChatMessages.CountAsync()));
    }

    [Fact]
    public async Task ChatAnswer_RepeatedIdempotencyKey_Returns200AndPublishesNothing()
    {
        var incidentId = await CreateIncidentAsync();
        await SeedSessionAsync("sess-4", Guid.Parse(incidentId));
        using var first = new HttpRequestMessage(HttpMethod.Post, "/internal/chat/sess-4/messages") { Content = HttpHelpers.Body(ChatBody()) };
        first.Headers.Add("X-Idempotency-Key", "answer-1");
        using var second = new HttpRequestMessage(HttpMethod.Post, "/internal/chat/sess-4/messages") { Content = HttpHelpers.Body(ChatBody()) };
        second.Headers.Add("X-Idempotency-Key", "answer-1");

        var created = await (await _client.SendAsync(first)).JsonAsync();
        var before = await IncidentEventCountAsync();
        var repeated = await _client.SendAsync(second);

        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(created.GetProperty("id").GetString(), (await repeated.JsonAsync()).GetProperty("id").GetString());
        Assert.Equal(before, await IncidentEventCountAsync());
        Assert.Equal(1, await _factory.WithDbAsync(db => db.ChatMessages.CountAsync()));
    }

    [Fact]
    public async Task AgentRun_Returns201_WithSnakeCaseOutcome_AndPublishesNothing()
    {
        var incidentId = await CreateIncidentAsync();
        var before = await IncidentEventCountAsync();
        var body = new
        {
            agent = "monitoring",
            task = "root-cause",
            incidentId,
            startedAt = "2026-12-12T09:59:00Z",
            durationMs = 21000,
            outcome = "needs_review",
            steps = new[] { new { name = "app_log", durationMs = 800, findings = 4 } },
        };

        var response = await _client.PostAsync("/internal/agent-runs", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var run = await response.JsonAsync();
        Assert.False(string.IsNullOrEmpty(run.GetProperty("id").GetString()));
        Assert.Equal("needs_review", run.GetProperty("outcome").GetString());
        Assert.Equal("app_log", run.GetProperty("steps")[0].GetProperty("name").GetString());
        Assert.Equal(before, await IncidentEventCountAsync());
    }

    [Fact]
    public async Task AgentRun_InvalidOutcome_Returns400()
    {
        var body = new { agent = "monitoring", task = "root-cause", startedAt = "2026-12-12T09:59:00Z", durationMs = 1, outcome = "maybe" };

        var response = await _client.PostAsync("/internal/agent-runs", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AgentRun_UnknownIncident_Returns422()
    {
        var body = new
        {
            agent = "monitoring",
            task = "root-cause",
            incidentId = Guid.NewGuid(),
            startedAt = "2026-12-12T09:59:00Z",
            durationMs = 1,
            outcome = "success",
        };

        var response = await _client.PostAsync("/internal/agent-runs", HttpHelpers.Body(body));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task AgentRun_RepeatedIdempotencyKey_Returns200WithTheStoredRun()
    {
        var body = new { agent = "monitoring", task = "root-cause", startedAt = "2026-12-12T09:59:00Z", durationMs = 5, outcome = "success" };
        using var first = new HttpRequestMessage(HttpMethod.Post, "/internal/agent-runs") { Content = HttpHelpers.Body(body) };
        first.Headers.Add("X-Idempotency-Key", "run-1");
        using var second = new HttpRequestMessage(HttpMethod.Post, "/internal/agent-runs") { Content = HttpHelpers.Body(body) };
        second.Headers.Add("X-Idempotency-Key", "run-1");

        var created = await (await _client.SendAsync(first)).JsonAsync();
        var repeated = await _client.SendAsync(second);

        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(created.GetProperty("id").GetString(), (await repeated.JsonAsync()).GetProperty("id").GetString());
        Assert.Equal(1, await _factory.WithDbAsync(db => db.AgentRuns.CountAsync()));
    }
}
