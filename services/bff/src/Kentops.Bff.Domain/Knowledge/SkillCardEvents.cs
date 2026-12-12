using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Domain.Knowledge;

/// <summary>skillCard block of skillcard.drafted and skillcard.approved (incident-event.v1.json).</summary>
public sealed record SkillCardBlock(string Id, string Title, string Status);

/// <summary>
/// Payload of skillcard.drafted / skillcard.approved on incidents.events. The base fields are the source incident's (the
/// schema requires an incident), so these events are only written for cards with a source incident.
/// </summary>
public sealed record SkillCardEventV1(
    Guid IncidentId,
    int Number,
    IncidentStatus Status,
    string Title,
    string Team,
    IReadOnlyList<string> Services,
    Severity Severity,
    DateTimeOffset UpdatedAt,
    SkillCardBlock SkillCard);

/// <summary>Event type names of the skill card events on incidents.events.</summary>
public static class SkillCardEventTypes
{
    public const string Drafted = "skillcard.drafted";
    public const string Approved = "skillcard.approved";
}
