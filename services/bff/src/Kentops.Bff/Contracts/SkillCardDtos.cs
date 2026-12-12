using System.Text.Json.Nodes;

namespace Kentops.Bff.Contracts;

/// <summary>Incident link of a skill card summary (bff-api.openapi.yaml, SkillCardSummary.incidents).</summary>
public sealed record SkillCardIncidentLinkDto(Guid IncidentId, int Number, string Role);

/// <summary>Skill card as listed to the UI (bff-api.openapi.yaml, SkillCardSummary).</summary>
public sealed record SkillCardSummaryDto(
    string Id,
    string Title,
    string Team,
    string Status,
    int UseCount,
    IReadOnlyList<string> UsedByServices,
    IReadOnlyList<SkillCardIncidentLinkDto> Incidents,
    DateTimeOffset UpdatedAt);

/// <summary>Skill card with its latest version (bff-api.openapi.yaml, SkillCardDetail). Card is skill-card.schema.json.</summary>
public sealed record SkillCardDetailDto(
    string Id,
    string Title,
    string Team,
    string Status,
    int UseCount,
    IReadOnlyList<string> UsedByServices,
    IReadOnlyList<SkillCardIncidentLinkDto> Incidents,
    DateTimeOffset UpdatedAt,
    JsonNode Card);
