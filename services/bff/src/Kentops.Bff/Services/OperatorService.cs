using Kentops.Bff.Auth;
using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>Payload of agent.tasks messages (contracts/schemas/agent-task.v1.json).</summary>
public sealed record AgentTaskPayload(Guid TaskId, string? SessionId, Guid? IncidentId, string? Text);

/// <summary>
/// Operator writes of /bff: feedback on an analysis and chat sessions/messages. Chat and feedback use the demo headers
/// as the actor; the AI side of a chat is answered through /internal and arrives as chat.message.
/// </summary>
public sealed class OperatorService(KentOpsDbContext db, TimeProvider clock)
{
    public const string AgentTaskSchema = "kentops.agent-task.v1";
    public const int MaxNoteLength = 2000;
    public const int MaxChatTextLength = 20_000;
    private const int MaxOperatorLength = 128;
    private const int MaxTeamLength = 64;
    private static readonly string[] Verdicts = ["correct", "wrong", "corrected"];

    /// <summary>
    /// Stores operator feedback (204). The first operator action of the incident is stamped once. A "wrong" verdict
    /// queues reanalyze.request on agent.tasks.
    /// </summary>
    public async Task SubmitFeedbackAsync(Guid incidentId, BffFeedbackRequest? request, string actor, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        if (request is null)
        {
            errors.Add("body", "a feedback body is required.");
        }
        else
        {
            if (request.Verdict is null || !Verdicts.Contains(request.Verdict, StringComparer.Ordinal))
            {
                errors.Add("verdict", "verdict must be one of correct, wrong, corrected.");
            }
            if (request.Note is { Length: > MaxNoteLength })
            {
                errors.Add("note", $"note must be at most {MaxNoteLength} characters.");
            }
        }
        FieldChecks.ThrowIfInvalid(errors);

        var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, cancellationToken)
            ?? throw ApiException.NotFound("Incident");
        var now = clock.GetUtcNow();
        var latestAnalysisId = await db.Analyses.AsNoTracking()
            .Where(a => a.IncidentId == incidentId)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var verdict = request!.Verdict!;
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        db.Feedback.Add(new Feedback
        {
            Id = Guid.NewGuid(),
            IncidentId = incidentId,
            AnalysisId = latestAnalysisId,
            Verdict = verdict,
            Comment = note,
            Operator = DemoHeaders.Truncate(actor, MaxOperatorLength),
            CreatedAt = now,
        });

        incident.FirstOperatorActionAt ??= now;

        if (verdict == "wrong")
        {
            db.Outbox.Add(OutboxMessageFactory.Create(
                StreamNames.AgentTasks,
                AgentTaskSchema,
                "reanalyze.request",
                new AgentTaskPayload(Guid.NewGuid(), null, incidentId, null),
                now));
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Creates a chat session (201). An incident id must exist (422 otherwise).</summary>
    public async Task<BffChatSessionDto> CreateChatSessionAsync(Guid? incidentId, string? team, CancellationToken cancellationToken)
    {
        if (incidentId is { } linked && !await db.Incidents.AnyAsync(i => i.Id == linked, cancellationToken))
        {
            throw ApiException.Unprocessable("Unknown incident", "incidentId does not exist.");
        }

        var session = new ChatSession
        {
            Id = "sess-" + Guid.NewGuid().ToString("N"),
            IncidentId = incidentId,
            Team = team is null ? null : DemoHeaders.Truncate(team, MaxTeamLength),
            CreatedAt = clock.GetUtcNow(),
        };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);
        return new BffChatSessionDto(session.Id, session.IncidentId, session.CreatedAt);
    }

    /// <summary>
    /// Stores the operator's message (202) and queues chat.request on agent.tasks with the message id as taskId. When the
    /// session belongs to an incident, the message is also published as chat.message on incidents.events.
    /// </summary>
    public async Task<BffChatMessageDto> PostChatMessageAsync(string sessionId, BffChatMessageRequest? request, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        FieldChecks.Required(errors, "text", request?.Text, MaxChatTextLength);
        FieldChecks.ThrowIfInvalid(errors);

        var session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken)
            ?? throw ApiException.NotFound("Chat session");

        var now = clock.GetUtcNow();
        var text = request!.Text!;
        var message = new ChatMessage
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            Role = "user",
            Text = text,
            IncidentId = session.IncidentId,
            CreatedAt = now,
        };
        db.ChatMessages.Add(message);

        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.AgentTasks,
            AgentTaskSchema,
            "chat.request",
            new AgentTaskPayload(message.Id, sessionId, session.IncidentId, text),
            now));

        if (session.IncidentId is { } linked)
        {
            var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == linked, cancellationToken);
            if (incident is not null)
            {
                db.Outbox.Add(OutboxMessageFactory.Create(
                    StreamNames.IncidentsEvents,
                    StreamSchemas.IncidentEvent,
                    StreamSchemas.ChatMessage,
                    IncidentEventV1.From(incident) with
                    {
                        ChatMessage = new ChatMessageBlock(sessionId, message.Id.ToString("D"), text, null, null, null),
                    },
                    now));
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return new BffChatMessageDto(message.Id, sessionId, "user", text, now, Usage: null);
    }

    /// <summary>Messages oldest first. 404 for an unknown session.</summary>
    public async Task<IReadOnlyList<BffChatMessageDto>> ListChatMessagesAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (!await db.ChatSessions.AnyAsync(s => s.Id == sessionId, cancellationToken))
        {
            throw ApiException.NotFound("Chat session");
        }

        var rows = await db.ChatMessages.AsNoTracking()
            .Where(m => m.SessionId == sessionId)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(cancellationToken);
        return rows.Select(m => new BffChatMessageDto(
            m.Id,
            m.SessionId,
            m.Role,
            m.Text,
            m.CreatedAt,
            m.Role == "assistant" ? new BffChatUsageDto(m.Model, m.Tokens, m.LatencyMs) : null)).ToList();
    }
}
