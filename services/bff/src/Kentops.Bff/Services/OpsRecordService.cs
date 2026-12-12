using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>
/// Records that are not incident artifacts: deployments, operator chat answers and agent runs. Only chat answers linked to
/// an incident publish (chat.message); the other two are stored only.
/// </summary>
public sealed class OpsRecordService(KentOpsDbContext db, TimeProvider clock)
{
    private const int MaxChatTextLength = 20_000;

    /// <summary>Stores a deployment event (201). Source defaults to manual.</summary>
    public async Task<WriteResult<DeploymentDto>> CreateDeploymentAsync(
        CreateDeploymentRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        FieldChecks.Required(errors, "service", request.Service, 128);
        FieldChecks.Required(errors, "imageTag", request.ImageTag, 256);
        if (request.DeployedAt is null)
        {
            errors.Add("deployedAt", "deployedAt is required.");
        }
        FieldChecks.ThrowIfInvalid(errors);

        var key = IdempotencyKeys.Build("deployments", idempotencyKey);
        if (key is not null)
        {
            var stored = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.IdempotencyKey == key, cancellationToken);
            if (stored is not null)
            {
                return new WriteResult<DeploymentDto>(ToDto(stored), Created: false);
            }
        }

        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            Service = request.Service!.Trim(),
            ImageTag = request.ImageTag!.Trim(),
            PreviousImageTag = request.PreviousImageTag?.Trim(),
            Revision = request.Revision?.Trim(),
            DeployedAt = request.DeployedAt!.Value,
            Source = request.Source ?? DeploymentSource.Manual,
            CreatedAt = clock.GetUtcNow(),
            IdempotencyKey = key,
        };
        db.Deployments.Add(deployment);
        await db.SaveChangesAsync(cancellationToken);
        return new WriteResult<DeploymentDto>(ToDto(deployment), Created: true);
    }

    /// <summary>
    /// Stores the AI answer for an operator chat session (201). The session must exist (404). The incident comes from the
    /// body or, when absent, from the session; an incident that is linked gets a chat.message event, otherwise nothing is
    /// published (the event schema requires an incident).
    /// </summary>
    public async Task<WriteResult<ChatMessageDto>> PostChatAnswerAsync(
        string sessionId,
        ChatAnswerRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        FieldChecks.Required(errors, "text", request.Text, MaxChatTextLength);
        FieldChecks.Required(errors, "model", request.Model, 128);
        if (request.Tokens is < 0)
        {
            errors.Add("tokens", "tokens must not be negative.");
        }
        if (request.LatencyMs is < 0)
        {
            errors.Add("latencyMs", "latencyMs must not be negative.");
        }
        FieldChecks.ThrowIfInvalid(errors);

        var key = IdempotencyKeys.Build("chat:" + sessionId, idempotencyKey);
        if (key is not null)
        {
            var stored = await db.ChatMessages.AsNoTracking().FirstOrDefaultAsync(m => m.IdempotencyKey == key, cancellationToken);
            if (stored is not null)
            {
                return new WriteResult<ChatMessageDto>(ToDto(stored), Created: false);
            }
        }

        var session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken)
            ?? throw ApiException.NotFound("Chat session");

        Incident? incident = null;
        if (request.IncidentId is { } requested)
        {
            incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == requested, cancellationToken)
                ?? throw ApiException.Unprocessable("Unknown incident", "incidentId does not exist.");
        }
        else if (session.IncidentId is { } linked)
        {
            incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == linked, cancellationToken);
        }

        var message = new ChatMessage
        {
            Id = Guid.NewGuid(),
            SessionId = sessionId,
            Role = "assistant",
            Text = request.Text!,
            Model = request.Model!.Trim(),
            Tokens = request.Tokens,
            LatencyMs = request.LatencyMs,
            IncidentId = incident?.Id,
            CreatedAt = clock.GetUtcNow(),
            IdempotencyKey = key,
        };
        db.ChatMessages.Add(message);

        if (incident is not null)
        {
            db.Outbox.Add(OutboxMessageFactory.Create(
                StreamNames.IncidentsEvents,
                StreamSchemas.IncidentEvent,
                StreamSchemas.ChatMessage,
                IncidentEventV1.From(incident) with
                {
                    ChatMessage = new ChatMessageBlock(
                        sessionId,
                        message.Id.ToString("D"),
                        message.Text,
                        message.Model,
                        message.Tokens,
                        message.LatencyMs),
                },
                message.CreatedAt));
        }

        await db.SaveChangesAsync(cancellationToken);
        return new WriteResult<ChatMessageDto>(ToDto(message), Created: true);
    }

    /// <summary>Records an agent run (201). Token and GPU counts are not part of this record (they come from the gateway).</summary>
    public async Task<WriteResult<AgentRunDto>> RecordAgentRunAsync(
        CreateAgentRunRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        FieldChecks.Required(errors, "agent", request.Agent, 64);
        FieldChecks.Required(errors, "task", request.Task, 64);
        if (request.StartedAt is null)
        {
            errors.Add("startedAt", "startedAt is required.");
        }
        if (request.DurationMs is null || request.DurationMs < 0)
        {
            errors.Add("durationMs", "durationMs is required and must not be negative.");
        }
        if (request.Outcome is null)
        {
            errors.Add("outcome", "outcome is required.");
        }
        for (var i = 0; request.Steps is not null && i < request.Steps.Count; i++)
        {
            var step = request.Steps[i];
            FieldChecks.Required(errors, $"steps[{i}].name", step.Name, 128);
            if (step.DurationMs is < 0)
            {
                errors.Add($"steps[{i}].durationMs", "durationMs must not be negative.");
            }
            if (step.Findings is < 0)
            {
                errors.Add($"steps[{i}].findings", "findings must not be negative.");
            }
        }
        FieldChecks.ThrowIfInvalid(errors);

        var key = IdempotencyKeys.Build("agent-runs", idempotencyKey);
        if (key is not null)
        {
            var stored = await db.AgentRuns.AsNoTracking().FirstOrDefaultAsync(r => r.IdempotencyKey == key, cancellationToken);
            if (stored is not null)
            {
                return new WriteResult<AgentRunDto>(ToDto(stored), Created: false);
            }
        }

        if (request.IncidentId is { } incidentId
            && !await db.Incidents.AnyAsync(i => i.Id == incidentId, cancellationToken))
        {
            throw ApiException.Unprocessable("Unknown incident", "incidentId does not exist.");
        }

        var run = new AgentRun
        {
            Id = Guid.NewGuid().ToString("D"),
            Agent = request.Agent!.Trim(),
            Task = request.Task!.Trim(),
            IncidentId = request.IncidentId,
            StartedAt = request.StartedAt!.Value,
            DurationMs = request.DurationMs!.Value,
            Outcome = request.Outcome!.Value,
            Steps = (request.Steps ?? []).Select(s => new AgentRunStep(s.Name!.Trim(), s.DurationMs, s.Findings)).ToList(),
            CreatedAt = clock.GetUtcNow(),
            IdempotencyKey = key,
        };
        db.AgentRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);
        return new WriteResult<AgentRunDto>(ToDto(run), Created: true);
    }

    internal static DeploymentDto ToDto(Deployment d) => new(
        d.Id,
        d.Service,
        d.ImageTag,
        d.PreviousImageTag,
        d.Revision,
        d.DeployedAt,
        d.Source);

    internal static ChatMessageDto ToDto(ChatMessage m) => new(
        m.Id,
        m.SessionId,
        m.Role,
        m.Text,
        m.Model,
        m.Tokens,
        m.LatencyMs,
        m.IncidentId,
        m.CreatedAt);

    internal static AgentRunDto ToDto(AgentRun r) => new(
        r.Id,
        r.Agent,
        r.Task,
        r.IncidentId,
        r.StartedAt,
        r.DurationMs,
        r.Outcome,
        r.Steps);
}
