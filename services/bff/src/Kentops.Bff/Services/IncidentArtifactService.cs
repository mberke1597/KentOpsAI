using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>
/// Incident artifacts written by the monitoring, suggestion and postmortem agents: evidence, suggestions, fix PRs and the
/// postmortem draft. Only suggestions, fix PRs and chat answers publish an incidents.events message (see the contract's
/// event table); evidence and postmortems are stored only.
/// </summary>
public sealed class IncidentArtifactService(KentOpsDbContext db, TimeProvider clock)
{
    public const int MaxEvidencePerRequest = 100;
    public const int MaxExcerptLength = 4000;
    private const int MaxMarkdownLength = 200_000;
    private static readonly string[] GuardValues = ["allowed", "needs_approval", "blocked"];

    /// <summary>
    /// Stores masked evidence (201). evidenceId is unique per incident: an id that is already stored is a 409, unless the
    /// whole batch repeats an X-Idempotency-Key, which returns the stored rows (200).
    /// </summary>
    public async Task<WriteResult<IReadOnlyList<EvidenceDto>>> AddEvidenceAsync(
        Guid incidentId,
        List<CreateEvidenceRequest>? items,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        if (items is null || items.Count == 0)
        {
            errors.Add("body", "at least one evidence item is required.");
        }
        else if (items.Count > MaxEvidencePerRequest)
        {
            errors.Add("body", $"at most {MaxEvidencePerRequest} evidence items per request.");
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                FieldChecks.Required(errors, $"items[{i}].evidenceId", item.EvidenceId, 128);
                if (!string.IsNullOrEmpty(item.EvidenceId) && !seen.Add(item.EvidenceId))
                {
                    errors.Add($"items[{i}].evidenceId", "evidenceId is repeated in this request.");
                }
                if (item.Kind is null)
                {
                    errors.Add($"items[{i}].kind", "kind is required.");
                }
                FieldChecks.Required(errors, $"items[{i}].source", item.Source, 64);
                FieldChecks.Required(errors, $"items[{i}].excerpt", item.Excerpt, MaxExcerptLength);
                if (item.Query is { Length: > MaxExcerptLength })
                {
                    errors.Add($"items[{i}].query", $"query must be at most {MaxExcerptLength} characters.");
                }
                if (item.Ts is null)
                {
                    errors.Add($"items[{i}].ts", "ts is required.");
                }
                if (item.PiiMaskedCount is < 0)
                {
                    errors.Add($"items[{i}].piiMaskedCount", "piiMaskedCount must not be negative.");
                }
            }
        }
        FieldChecks.ThrowIfInvalid(errors);

        var key = IdempotencyKeys.Build("evidence:" + incidentId.ToString("D"), idempotencyKey);
        if (key is not null)
        {
            var stored = await db.EvidenceItems.AsNoTracking()
                .Where(e => e.IdempotencyKey == key)
                .OrderBy(e => e.CreatedAt).ThenBy(e => e.EvidenceId)
                .ToListAsync(cancellationToken);
            if (stored.Count > 0)
            {
                return new WriteResult<IReadOnlyList<EvidenceDto>>(stored.Select(ToDto).ToList(), Created: false);
            }
        }

        await RequireIncidentAsync(incidentId, cancellationToken);

        var evidenceIds = items!.Select(i => i.EvidenceId!).ToList();
        var clashes = await db.EvidenceItems.AsNoTracking()
            .Where(e => e.IncidentId == incidentId && evidenceIds.Contains(e.EvidenceId))
            .Select(e => e.EvidenceId)
            .ToListAsync(cancellationToken);
        if (clashes.Count > 0)
        {
            throw ApiException.Conflict($"evidenceId already stored for this incident: {string.Join(", ", clashes)}.");
        }

        var now = clock.GetUtcNow();
        var rows = items!.Select(item => new EvidenceItem
        {
            Id = Guid.NewGuid(),
            IncidentId = incidentId,
            EvidenceId = item.EvidenceId!,
            Kind = item.Kind!.Value,
            Source = item.Source!,
            Query = item.Query,
            Excerpt = item.Excerpt!,
            PiiMaskedCount = item.PiiMaskedCount,
            Ts = item.Ts!.Value,
            CreatedAt = now,
            IdempotencyKey = key,
        }).ToList();
        db.EvidenceItems.AddRange(rows);
        await db.SaveChangesAsync(cancellationToken);
        return new WriteResult<IReadOnlyList<EvidenceDto>>(rows.Select(ToDto).ToList(), Created: true);
    }

    /// <summary>Stores a suggestion set (201) and publishes suggestion.ready.</summary>
    public async Task<WriteResult<SuggestionDto>> AddSuggestionsAsync(
        Guid incidentId,
        CreateSuggestionRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        if (request.Steps is null)
        {
            errors.Add("steps", "steps is required.");
        }
        else
        {
            for (var i = 0; i < request.Steps.Count; i++)
            {
                var step = request.Steps[i];
                if (step.Order is null || step.Order < 0)
                {
                    errors.Add($"steps[{i}].order", "order is required and must not be negative.");
                }
                FieldChecks.Required(errors, $"steps[{i}].titleTr", step.TitleTr);
                if (step.Guard is not null && !GuardValues.Contains(step.Guard))
                {
                    errors.Add($"steps[{i}].guard", "guard must be one of allowed, needs_approval, blocked or null.");
                }
            }
        }
        if (request.RunbookIds?.Any(string.IsNullOrWhiteSpace) == true)
        {
            errors.Add("runbookIds", "runbook ids must not be empty.");
        }
        for (var i = 0; request.SimilarSkillCards is not null && i < request.SimilarSkillCards.Count; i++)
        {
            var card = request.SimilarSkillCards[i];
            FieldChecks.Required(errors, $"similarSkillCards[{i}].id", card.Id, 128);
            FieldChecks.Required(errors, $"similarSkillCards[{i}].team", card.Team, 64);
            if (card.Score is null || card.Score < 0 || card.Score > 1)
            {
                errors.Add($"similarSkillCards[{i}].score", "score is required and must be between 0 and 1.");
            }
        }
        FieldChecks.ThrowIfInvalid(errors);

        var key = IdempotencyKeys.Build("suggestions:" + incidentId.ToString("D"), idempotencyKey);
        if (key is not null)
        {
            var stored = await db.Suggestions.AsNoTracking().FirstOrDefaultAsync(s => s.IdempotencyKey == key, cancellationToken);
            if (stored is not null)
            {
                return new WriteResult<SuggestionDto>(ToDto(stored), Created: false);
            }
        }

        var incident = await RequireIncidentAsync(incidentId, cancellationToken);
        var now = clock.GetUtcNow();
        var suggestion = new Suggestion
        {
            Id = Guid.NewGuid(),
            IncidentId = incidentId,
            Steps = request.Steps!.Select(s => new SuggestionStep(s.Order!.Value, s.TitleTr!.Trim(), s.Guard)).ToList(),
            RunbookIds = (request.RunbookIds ?? []).ToList(),
            SimilarSkillCards = (request.SimilarSkillCards ?? [])
                .Select(c => new SimilarSkillCard(c.Id!, c.Title, c.Team!, c.Score!.Value))
                .ToList(),
            CreatedAt = now,
            IdempotencyKey = key,
        };
        db.Suggestions.Add(suggestion);

        incident.Touch(now);
        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            StreamSchemas.SuggestionReady,
            IncidentEventV1.From(incident) with
            {
                Suggestion = new SuggestionBlock(
                    suggestion.Id,
                    suggestion.Steps.Count,
                    suggestion.SimilarSkillCards.Select(c => c.Id).ToList()),
            },
            now));
        await db.SaveChangesAsync(cancellationToken);
        return new WriteResult<SuggestionDto>(ToDto(suggestion), Created: true);
    }

    /// <summary>
    /// Registers a fix PR opened by the suggestion agent (201, stored with status open). The same repo and number is a 409.
    /// Publishes fixpr.opened with state "waiting".
    /// </summary>
    public async Task<WriteResult<FixPrDto>> RegisterFixPrAsync(
        Guid incidentId,
        CreateFixPrRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        FieldChecks.Required(errors, "repo", request.Repo, 256);
        FieldChecks.Required(errors, "url", request.Url, 2048);
        FieldChecks.Required(errors, "branch", request.Branch, 256);
        FieldChecks.Required(errors, "changeSummary", request.ChangeSummary);
        if (request.Number is null || request.Number < 1)
        {
            errors.Add("number", "number is required and must be 1 or higher.");
        }
        if (request.Kind is null)
        {
            errors.Add("kind", "kind is required.");
        }
        FieldChecks.ThrowIfInvalid(errors);

        var key = IdempotencyKeys.Build("fix-prs:" + incidentId.ToString("D"), idempotencyKey);
        if (key is not null)
        {
            var stored = await db.FixPrs.AsNoTracking().FirstOrDefaultAsync(f => f.IdempotencyKey == key, cancellationToken);
            if (stored is not null)
            {
                return new WriteResult<FixPrDto>(ToDto(stored), Created: false);
            }
        }

        var incident = await RequireIncidentAsync(incidentId, cancellationToken);
        var repo = request.Repo!.Trim();
        var number = request.Number!.Value;
        if (await db.FixPrs.AnyAsync(f => f.Repo == repo && f.Number == number, cancellationToken))
        {
            throw ApiException.Conflict($"fix PR {repo}#{number} is already registered.");
        }

        var now = clock.GetUtcNow();
        var fixPr = new FixPr
        {
            Id = Guid.NewGuid(),
            IncidentId = incidentId,
            Repo = repo,
            Number = number,
            Url = request.Url!.Trim(),
            Branch = request.Branch!.Trim(),
            Title = request.Title,
            Service = request.Service,
            ChangeSummary = request.ChangeSummary!.Trim(),
            Kind = request.Kind!.Value,
            Status = FixPrStatus.Open,
            CreatedAt = now,
            UpdatedAt = now,
            IdempotencyKey = key,
        };
        db.FixPrs.Add(fixPr);

        incident.Touch(now);
        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            StreamSchemas.FixPrOpened,
            IncidentEventV1.From(incident) with { FixPr = new FixPrBlock(fixPr.Number, fixPr.Url, "waiting") },
            now));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            // Another replica registered the same repo and number first.
            throw ApiException.Conflict($"fix PR {repo}#{number} is already registered.");
        }
        return new WriteResult<FixPrDto>(ToDto(fixPr), Created: true);
    }

    /// <summary>Stores a postmortem draft (201). No event is published.</summary>
    public async Task<WriteResult<PostmortemDto>> AddPostmortemAsync(
        Guid incidentId,
        CreatePostmortemRequest request,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        FieldChecks.Required(errors, "markdown", request.Markdown, MaxMarkdownLength);
        FieldChecks.ThrowIfInvalid(errors);

        var key = IdempotencyKeys.Build("postmortem:" + incidentId.ToString("D"), idempotencyKey);
        if (key is not null)
        {
            var stored = await db.Postmortems.AsNoTracking().FirstOrDefaultAsync(p => p.IdempotencyKey == key, cancellationToken);
            if (stored is not null)
            {
                return new WriteResult<PostmortemDto>(ToDto(stored), Created: false);
            }
        }

        await RequireIncidentAsync(incidentId, cancellationToken);
        var postmortem = new Postmortem
        {
            Id = Guid.NewGuid(),
            IncidentId = incidentId,
            Markdown = request.Markdown!,
            AgentRunId = request.AgentRunId,
            CreatedAt = clock.GetUtcNow(),
            IdempotencyKey = key,
        };
        db.Postmortems.Add(postmortem);
        await db.SaveChangesAsync(cancellationToken);
        return new WriteResult<PostmortemDto>(ToDto(postmortem), Created: true);
    }

    private async Task<Incident> RequireIncidentAsync(Guid incidentId, CancellationToken cancellationToken) =>
        await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, cancellationToken)
        ?? throw ApiException.NotFound("Incident");

    internal static EvidenceDto ToDto(EvidenceItem e) => new(
        e.EvidenceId,
        e.Kind,
        e.Source,
        e.Query,
        e.Excerpt,
        e.PiiMaskedCount,
        e.Ts,
        e.IncidentId);

    internal static SuggestionDto ToDto(Suggestion s) => new(
        s.Id,
        s.IncidentId,
        s.Steps,
        s.RunbookIds,
        s.SimilarSkillCards,
        s.CreatedAt);

    internal static FixPrDto ToDto(FixPr f) => new(
        f.Id,
        f.IncidentId,
        f.Repo,
        f.Number,
        f.Url,
        f.Branch,
        f.Title,
        f.Service,
        f.ChangeSummary,
        f.Kind,
        f.Status,
        f.CreatedAt);

    internal static PostmortemDto ToDto(Postmortem p) => new(p.Id, p.IncidentId, p.Markdown, p.AgentRunId, p.CreatedAt);
}
