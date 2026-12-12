using System.Net;
using System.Text.Json;
using Kentops.Bff.Auth;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Operator feedback, chat sessions and messages on /bff, and the agent.tasks and chat.message messages they queue.</summary>
public sealed class OperatorChatTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);

    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public OperatorChatTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<Guid> SeedIncidentAsync(int number = 1)
    {
        var id = Guid.NewGuid();
        await _factory.WithDbAsync(async db =>
        {
            db.Incidents.Add(new Incident
            {
                Id = id,
                Number = number,
                Status = IncidentStatus.Analyzing,
                Title = "Odeme",
                Team = "odeme",
                Services = ["odeme-api"],
                Severity = Severity.Critical,
                CreatedAt = T0,
                UpdatedAt = T0,
            });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private Task<HttpResponseMessage> PostFeedbackAsync(Guid id, object body, string? role = null, string? team = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/bff/incidents/{id}/feedback") { Content = HttpHelpers.Body(body) };
        if (role is not null)
        {
            request.Headers.Add(DemoHeaders.RoleHeader, role);
        }
        if (team is not null)
        {
            request.Headers.Add(DemoHeaders.TeamHeader, team);
        }
        return _client.SendAsync(request);
    }

    [Fact]
    public async Task Feedback_Returns204_StoresRow_AndStampsFirstOperatorActionOnce()
    {
        var id = await SeedIncidentAsync();

        var first = await PostFeedbackAsync(id, new { verdict = "correct" }, "operator", "odeme");
        var firstAt = _factory.Clock.GetUtcNow();
        _factory.Clock.Advance(TimeSpan.FromMinutes(7));
        var second = await PostFeedbackAsync(id, new { verdict = "corrected", note = "Asil neden sertifika" }, "operator", "odeme");

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        var (rows, stamped) = await _factory.WithDbAsync(async db =>
        {
            var feedback = await db.Feedback.AsNoTracking().Where(f => f.IncidentId == id).ToListAsync();
            var incident = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == id);
            return (feedback, incident.FirstOperatorActionAt);
        });
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Verdict == "corrected" && r.Comment == "Asil neden sertifika" && r.Operator == "operator/odeme");
        // The first feedback stamps its time; the second one (seven minutes later) keeps it.
        Assert.Equal(firstAt, stamped);
    }

    [Fact]
    public async Task Feedback_WithoutHeaders_RecordsDashDashActor()
    {
        var id = await SeedIncidentAsync();

        await PostFeedbackAsync(id, new { verdict = "correct" });

        var row = await _factory.WithDbAsync(db => db.Feedback.AsNoTracking().SingleAsync());
        Assert.Equal("-/-", row.Operator);
    }

    [Fact]
    public async Task Feedback_WrongVerdict_QueuesReanalyzeRequest()
    {
        var id = await SeedIncidentAsync();

        await PostFeedbackAsync(id, new { verdict = "wrong" });

        var message = Assert.Single((await _factory.DrainOutboxAsync()).On(StreamNames.AgentTasks));
        var envelope = message.Root;
        Assert.Equal("kentops.agent-task.v1", envelope.GetProperty("schema").GetString());
        Assert.Equal("reanalyze.request", envelope.GetProperty("type").GetString());
        Assert.Null(ContractFiles.ValidationError("agent-task.v1.json", envelope.GetProperty("payload")));
        Assert.Equal(id.ToString(), envelope.GetProperty("payload").GetProperty("incidentId").GetString());
    }

    [Theory]
    [InlineData("{\"verdict\":\"maybe\"}")]
    [InlineData("{}")]
    public async Task Feedback_InvalidVerdict_Is400(string body)
    {
        var id = await SeedIncidentAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/bff/incidents/{id}/feedback")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await _factory.WithDbAsync(db => db.Feedback.CountAsync()));
    }

    [Fact]
    public async Task Feedback_NoteTooLong_Is400_AndUnknownIncident_Is404()
    {
        var id = await SeedIncidentAsync();

        var tooLong = await PostFeedbackAsync(id, new { verdict = "correct", note = new string('a', 2001) });
        var unknown = await PostFeedbackAsync(Guid.NewGuid(), new { verdict = "correct" });

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(unknown));
    }

    [Fact]
    public async Task CreateSession_Returns201_AndUnknownIncidentIs422()
    {
        var incidentId = await SeedIncidentAsync();

        var linked = await _client.PostAsync("/bff/chat/sessions", HttpHelpers.Body(new { incidentId }));
        var anonymous = await _client.PostAsync("/bff/chat/sessions", HttpHelpers.Body(new { incidentId = (Guid?)null }));
        var unknown = await _client.PostAsync("/bff/chat/sessions", HttpHelpers.Body(new { incidentId = Guid.NewGuid() }));

        Assert.Equal(HttpStatusCode.Created, linked.StatusCode);
        var session = await linked.JsonAsync();
        Assert.StartsWith("sess-", session.GetProperty("id").GetString());
        Assert.Equal(incidentId.ToString(), session.GetProperty("incidentId").GetString());
        Assert.Equal(HttpStatusCode.Created, anonymous.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await anonymous.JsonAsync()).GetProperty("incidentId").ValueKind);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
    }

    [Fact]
    public async Task PostMessage_Returns202_QueuesChatRequest_AndPublishesChatMessageForIncidentSession()
    {
        var incidentId = await SeedIncidentAsync();
        var session = await (await _client.PostAsync("/bff/chat/sessions", HttpHelpers.Body(new { incidentId }))).JsonAsync();
        var sessionId = session.GetProperty("id").GetString()!;

        var response = await _client.PostAsync($"/bff/chat/sessions/{sessionId}/messages", HttpHelpers.Body(new { text = "Bu alarm neden tetiklendi?" }));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await response.JsonAsync();
        Assert.Equal("user", accepted.GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, accepted.GetProperty("usage").ValueKind);

        var published = await _factory.DrainOutboxAsync();
        var task = Assert.Single(published.On(StreamNames.AgentTasks)).Root;
        Assert.Equal("chat.request", task.GetProperty("type").GetString());
        Assert.Equal("kentops.agent-task.v1", task.GetProperty("schema").GetString());
        Assert.Null(ContractFiles.ValidationError("streams-envelope.json", task));
        var payload = task.GetProperty("payload");
        Assert.Null(ContractFiles.ValidationError("agent-task.v1.json", payload));
        Assert.Equal(accepted.GetProperty("id").GetString(), payload.GetProperty("taskId").GetString());
        Assert.Equal(sessionId, payload.GetProperty("sessionId").GetString());
        Assert.Equal("Bu alarm neden tetiklendi?", payload.GetProperty("text").GetString());

        var chat = Assert.Single(published.On(StreamNames.IncidentsEvents));
        var payloadChat = IncidentEvents.AssertValid(chat, StreamSchemas.ChatMessage);
        Assert.Equal(sessionId, payloadChat.GetProperty("chatMessage").GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task PostMessage_AnonymousSession_QueuesTaskWithoutIncidentEvent()
    {
        var session = await (await _client.PostAsync("/bff/chat/sessions", HttpHelpers.Body(new { incidentId = (Guid?)null }))).JsonAsync();

        var response = await _client.PostAsync($"/bff/chat/sessions/{session.GetProperty("id").GetString()}/messages", HttpHelpers.Body(new { text = "Merhaba" }));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var published = await _factory.DrainOutboxAsync();
        Assert.Single(published.On(StreamNames.AgentTasks));
        Assert.Empty(published.On(StreamNames.IncidentsEvents));
    }

    [Fact]
    public async Task PostMessage_ValidationAndUnknownSession()
    {
        var session = await (await _client.PostAsync("/bff/chat/sessions", HttpHelpers.Body(new { incidentId = (Guid?)null }))).JsonAsync();
        var sessionId = session.GetProperty("id").GetString()!;

        var blank = await _client.PostAsync($"/bff/chat/sessions/{sessionId}/messages", HttpHelpers.Body(new { text = "   " }));
        var unknown = await _client.PostAsync("/bff/chat/sessions/sess-missing/messages", HttpHelpers.Body(new { text = "Merhaba" }));

        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Empty((await _factory.DrainOutboxAsync()).On(StreamNames.AgentTasks));
    }

    [Fact]
    public async Task ListMessages_OldestFirst_WithUsageOnAssistantOnly_AndUnknownSessionIs404()
    {
        var session = await (await _client.PostAsync("/bff/chat/sessions", HttpHelpers.Body(new { incidentId = (Guid?)null }))).JsonAsync();
        var sessionId = session.GetProperty("id").GetString()!;
        await _client.PostAsync($"/bff/chat/sessions/{sessionId}/messages", HttpHelpers.Body(new { text = "Soru" }));
        await _factory.WithDbAsync(async db =>
        {
            db.ChatMessages.Add(new ChatMessage
            {
                Id = Guid.NewGuid(),
                SessionId = sessionId,
                Role = "assistant",
                Text = "Havuz kullanimi %100.",
                Model = "qwen2.5:7b",
                Tokens = 420,
                LatencyMs = 5200,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(1),
            });
            await db.SaveChangesAsync();
        });

        var list = await (await _client.GetAsync($"/bff/chat/sessions/{sessionId}/messages")).JsonAsync();
        var missing = await _client.GetAsync("/bff/chat/sessions/sess-missing/messages");

        Assert.Equal(2, list.GetArrayLength());
        Assert.Equal("user", list[0].GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, list[0].GetProperty("usage").ValueKind);
        var assistant = list[1];
        Assert.Equal("assistant", assistant.GetProperty("role").GetString());
        Assert.Equal(420, assistant.GetProperty("usage").GetProperty("tokens").GetInt32());
        Assert.Equal("qwen2.5:7b", assistant.GetProperty("usage").GetProperty("model").GetString());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
