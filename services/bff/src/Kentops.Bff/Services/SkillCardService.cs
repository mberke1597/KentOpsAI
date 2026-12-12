using System.Text.Json.Nodes;
using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>
/// Skill card lifecycle. draft -> approved | rejected; approved -> superseded when a newer version is approved.
/// Approval embeds the card into knowledge_chunks (the only write path into the knowledge base) and both writes share one
/// SaveChanges with the outbox row. Writes that need an operator check the X-KentOps-Role header.
/// </summary>
public sealed class SkillCardService(
    KentOpsDbContext db,
    IKnowledgeStore store,
    VerifiedEmbedder embedder,
    TimeProvider clock)
{
    public const string OperatorRole = "operator";

    /// <summary>POST /internal/skill-cards. Idempotent on (id, version): the same body returns 200, a different one 409.</summary>
    public async Task<WriteResult<JsonNode>> CreateDraftAsync(JsonNode? body, CancellationToken cancellationToken)
    {
        ThrowIfInvalid(body);
        RequireDraftStatus(body!);
        var incoming = AsDraft((JsonObject)body!);

        var id = SkillCardRules.IdOf(incoming);
        var version = SkillCardRules.VersionOf(incoming);
        var header = await db.SkillCards.Include(c => c.Versions).FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (header is not null)
        {
            var existing = header.Versions.FirstOrDefault(v => v.Version == version);
            if (existing is not null)
            {
                var stored = JsonNode.Parse(existing.Body)!;
                if (SkillCardRules.SameAuthoredContent(stored, incoming))
                {
                    return new WriteResult<JsonNode>(stored, Created: false);
                }
                throw ApiException.Conflict($"Skill card {id} version {version} already exists with a different body.");
            }
            if (version <= header.LatestVersion)
            {
                throw ApiException.Conflict($"Version must be greater than the latest version ({header.LatestVersion}) of {id}.");
            }
        }

        var now = clock.GetUtcNow();
        var sourceId = SourceIncidentOf(incoming);
        var source = sourceId is null ? null : await db.Incidents.FirstOrDefaultAsync(i => i.Id == sourceId, cancellationToken);
        var title = SkillCardRules.TitleOf(incoming);

        if (header is null)
        {
            header = new SkillCard { Id = id, CreatedAt = now };
            db.SkillCards.Add(header);
        }
        header.LatestVersion = version;
        header.Status = SkillCardStatus.Draft;
        header.Title = title;
        header.Team = SkillCardRules.TeamOf(incoming);
        header.ServiceType = SkillCardRules.ServiceTypeOf(incoming);
        header.CreatedBy = SkillCardRules.CreatedByOf(incoming);
        header.SourceIncidentId = sourceId;
        header.ApprovedBy = null;
        header.ApprovedAt = null;
        header.UpdatedAt = now;

        db.SkillCardVersions.Add(new SkillCardVersion
        {
            CardId = id,
            Version = version,
            Status = SkillCardStatus.Draft,
            Body = incoming.ToJsonString(),
            Revision = 0,
            CreatedAt = now,
            UpdatedAt = now,
        });

        if (source is not null)
        {
            db.Outbox.Add(EventFor(SkillCardEventTypes.Drafted, source, new SkillCardBlock(id, title, SkillCardStatus.Draft), now));
        }

        await db.SaveChangesAsync(cancellationToken);
        return new WriteResult<JsonNode>(incoming, Created: true);
    }

    /// <summary>GET /bff/skill-cards. Newest first; <paramref name="service"/> matches the services of the source incident.</summary>
    public async Task<IReadOnlyList<SkillCardSummaryDto>> ListAsync(string? status, string? team, string? service, CancellationToken cancellationToken)
    {
        var query = db.SkillCards.AsNoTracking().AsQueryable();
        if (status is not null)
        {
            query = query.Where(c => c.Status == status);
        }
        if (team is not null)
        {
            query = query.Where(c => c.Team == team);
        }

        var headers = await query.OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var incidents = await LoadSourceIncidentsAsync(headers, cancellationToken);
        return headers
            .Select(h => Summary(h, incidents))
            .Where(s => service is null || s.UsedByServices.Contains(service, StringComparer.Ordinal))
            .ToList();
    }

    /// <summary>GET /bff/skill-cards/{id}: the latest version. 404 when the id is unknown.</summary>
    public async Task<SkillCardDetailDto> GetAsync(string id, CancellationToken cancellationToken)
    {
        var header = await db.SkillCards.AsNoTracking().Include(c => c.Versions).FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            ?? throw ApiException.NotFound("Skill card");
        return await DetailAsync(header, cancellationToken);
    }

    /// <summary>PUT /bff/skill-cards/{id}: operator edit of the latest draft version. Keeps the version row (revision + 1).</summary>
    public async Task<SkillCardDetailDto> UpdateDraftAsync(string id, JsonNode? body, string? role, CancellationToken cancellationToken)
    {
        RequireOperator(role);
        ThrowIfInvalid(body);
        RequireDraftStatus(body!);
        var incoming = AsDraft((JsonObject)body!);
        if (SkillCardRules.IdOf(incoming) != id)
        {
            throw ApiException.Validation(new Dictionary<string, string[]> { ["id"] = ["id must match the path."] });
        }

        var header = await db.SkillCards.Include(c => c.Versions).FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            ?? throw ApiException.NotFound("Skill card");
        var latest = Latest(header);
        if (latest.Status != SkillCardStatus.Draft)
        {
            throw ApiException.Conflict("Card is not a draft.");
        }
        if (SkillCardRules.VersionOf(incoming) != header.LatestVersion)
        {
            throw ApiException.Conflict($"Only the latest version ({header.LatestVersion}) can be edited.");
        }

        var now = clock.GetUtcNow();
        latest.Body = incoming.ToJsonString();
        latest.Revision++;
        latest.UpdatedAt = now;
        header.Title = SkillCardRules.TitleOf(incoming);
        header.Team = SkillCardRules.TeamOf(incoming);
        header.ServiceType = SkillCardRules.ServiceTypeOf(incoming);
        header.CreatedBy = SkillCardRules.CreatedByOf(incoming);
        header.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        return await DetailAsync(header, cancellationToken);
    }

    /// <summary>
    /// POST /bff/skill-cards/{id}/approve. Embeds the card, replaces its chunks, marks the previously approved version
    /// superseded and emits skillcard.approved (when the card has a source incident).
    /// </summary>
    public async Task<SkillCardDetailDto> ApproveAsync(string id, string? role, string? team, CancellationToken cancellationToken)
    {
        RequireOperator(role);
        if (string.IsNullOrWhiteSpace(team))
        {
            throw ApiException.Validation(new Dictionary<string, string[]> { ["X-KentOps-Team"] = ["The approving team is required."] });
        }

        var header = await db.SkillCards.Include(c => c.Versions).FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            ?? throw ApiException.NotFound("Skill card");
        var latest = Latest(header);
        if (latest.Status != SkillCardStatus.Draft)
        {
            throw ApiException.Unprocessable("Illegal transition", $"Only a draft can be approved; this card is {latest.Status}.");
        }

        var body = JsonNode.Parse(latest.Body)!.AsObject();
        var embeddingText = SkillCardRules.BuildEmbeddingText(body);
        var vectors = await embedder.EmbedAsync([embeddingText], cancellationToken);
        var now = clock.GetUtcNow();
        var approvedBy = $"{team.Trim()}/{OperatorRole}";

        // Knowledge first: when the embedding or the insert fails, the card stays a draft. Chunks of the superseded
        // version go in the same step; the view also requires the version row to be approved.
        await store.DeleteSourceAsync(KnowledgeSourceTypes.SkillCard, id, cancellationToken);
        await store.InsertAsync(
        [
            new KnowledgeChunk(
                KnowledgeSourceTypes.SkillCard,
                id,
                latest.Version,
                0,
                header.Team,
                embeddingText,
                MarkdownChunker.ContentHash(KnowledgeSourceTypes.SkillCard, id, latest.Version, embeddingText),
                vectors[0],
                SkillCardMetadata(body, latest.Version)),
        ], cancellationToken);

        foreach (var older in header.Versions.Where(v => v.Version != latest.Version && v.Status == SkillCardStatus.Approved))
        {
            older.Status = SkillCardStatus.Superseded;
            older.Body = SkillCardRules.WithStatus(JsonNode.Parse(older.Body)!, SkillCardStatus.Superseded).ToJsonString();
            older.UpdatedAt = now;
        }

        latest.Status = SkillCardStatus.Approved;
        latest.Body = SkillCardRules.WithStatus(body, SkillCardStatus.Approved, approvedBy, now, embeddingText).ToJsonString();
        latest.UpdatedAt = now;
        header.Status = SkillCardStatus.Approved;
        header.ApprovedBy = approvedBy;
        header.ApprovedAt = now;
        header.UpdatedAt = now;

        var source = header.SourceIncidentId is { } sourceId
            ? await db.Incidents.FirstOrDefaultAsync(i => i.Id == sourceId, cancellationToken)
            : null;
        if (source is not null)
        {
            db.Outbox.Add(EventFor(SkillCardEventTypes.Approved, source, new SkillCardBlock(id, header.Title, SkillCardStatus.Approved), now));
        }

        await db.SaveChangesAsync(cancellationToken);
        return await DetailAsync(header, cancellationToken);
    }

    /// <summary>POST /bff/skill-cards/{id}/reject. Only a draft can be rejected.</summary>
    public async Task<SkillCardDetailDto> RejectAsync(string id, string? role, CancellationToken cancellationToken)
    {
        RequireOperator(role);
        var header = await db.SkillCards.Include(c => c.Versions).FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            ?? throw ApiException.NotFound("Skill card");
        var latest = Latest(header);
        if (latest.Status != SkillCardStatus.Draft)
        {
            throw ApiException.Unprocessable("Illegal transition", $"Only a draft can be rejected; this card is {latest.Status}.");
        }

        var now = clock.GetUtcNow();
        latest.Status = SkillCardStatus.Rejected;
        latest.Body = SkillCardRules.WithStatus(JsonNode.Parse(latest.Body)!, SkillCardStatus.Rejected).ToJsonString();
        latest.UpdatedAt = now;
        header.Status = SkillCardStatus.Rejected;
        header.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        return await DetailAsync(header, cancellationToken);
    }

    /// <summary>Operator writes need the X-KentOps-Role: operator header. Anything else is 403.</summary>
    public static void RequireOperator(string? role)
    {
        if (!string.Equals(role?.Trim(), OperatorRole, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(StatusCodes.Status403Forbidden, "Forbidden", "The operator role is required (X-KentOps-Role: operator).");
        }
    }

    /// <summary>Agents and operator edits send status draft; approval and rejection are separate actions.</summary>
    private static void RequireDraftStatus(JsonNode body)
    {
        if (SkillCardRules.StatusOf(body) != SkillCardStatus.Draft)
        {
            throw ApiException.Unprocessable("Status must be draft", "Approval is a human action in the BFF; send status draft.");
        }
    }

    private static void ThrowIfInvalid(JsonNode? body)
    {
        var errors = SkillCardRules.Validate(body);
        if (errors.Count == 0)
        {
            return;
        }
        throw ApiException.Validation(errors
            .GroupBy(e => e.Field, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray(), StringComparer.Ordinal));
    }

    /// <summary>A copy of the body with the BFF-owned fields reset: status draft, no approval, no embedding text.</summary>
    private static JsonObject AsDraft(JsonObject body)
    {
        var copy = SkillCardRules.WithStatus(body, SkillCardStatus.Draft);
        copy.Remove("approvedBy");
        copy.Remove("approvedAt");
        copy.Remove("embeddingText");
        return copy;
    }

    private static SkillCardVersion Latest(SkillCard header) =>
        header.Versions.Single(v => v.Version == header.LatestVersion);

    private static Guid? SourceIncidentOf(JsonNode body) =>
        body["sourceIncidentId"] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? Guid.Parse(value.GetValue<string>())
            : null;

    private static string SkillCardMetadata(JsonObject body, int version) => System.Text.Json.JsonSerializer.Serialize(new
    {
        id = SkillCardRules.IdOf(body),
        version,
        title = SkillCardRules.TitleOf(body),
        serviceType = SkillCardRules.ServiceTypeOf(body),
        fixKind = body["fixKind"]?.GetValue<string>(),
        sourceType = KnowledgeSourceTypes.SkillCard,
    });

    private static OutboxMessage EventFor(string type, Incident incident, SkillCardBlock block, DateTimeOffset now) =>
        OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            type,
            new SkillCardEventV1(
                incident.Id,
                incident.Number,
                incident.Status,
                incident.Title,
                incident.Team,
                incident.Services,
                incident.Severity,
                incident.UpdatedAt,
                block),
            now);

    private async Task<Dictionary<Guid, Incident>> LoadSourceIncidentsAsync(IEnumerable<SkillCard> headers, CancellationToken cancellationToken)
    {
        var ids = headers.Where(h => h.SourceIncidentId is not null).Select(h => h.SourceIncidentId!.Value).Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, Incident>();
        }
        var incidents = await db.Incidents.AsNoTracking().Where(i => ids.Contains(i.Id)).ToListAsync(cancellationToken);
        return incidents.ToDictionary(i => i.Id);
    }

    private async Task<SkillCardDetailDto> DetailAsync(SkillCard header, CancellationToken cancellationToken)
    {
        var incidents = await LoadSourceIncidentsAsync([header], cancellationToken);
        var summary = Summary(header, incidents);
        return new SkillCardDetailDto(
            summary.Id,
            summary.Title,
            summary.Team,
            summary.Status,
            summary.UseCount,
            summary.UsedByServices,
            summary.Incidents,
            summary.UpdatedAt,
            JsonNode.Parse(Latest(header).Body)!);
    }

    /// <summary>
    /// Usage statistics: the source incident is the only use recorded so far (role source), so useCount is 0 or 1.
    /// Suggestion-based reuse is not counted yet.
    /// </summary>
    private static SkillCardSummaryDto Summary(SkillCard header, IReadOnlyDictionary<Guid, Incident> incidents)
    {
        var links = new List<SkillCardIncidentLinkDto>();
        var services = new List<string>();
        if (header.SourceIncidentId is { } sourceId && incidents.TryGetValue(sourceId, out var source))
        {
            links.Add(new SkillCardIncidentLinkDto(source.Id, source.Number, "source"));
            services.AddRange(source.Services.Distinct(StringComparer.Ordinal));
        }
        return new SkillCardSummaryDto(
            header.Id,
            header.Title,
            header.Team,
            header.Status,
            links.Count,
            services,
            links,
            header.UpdatedAt);
    }
}
