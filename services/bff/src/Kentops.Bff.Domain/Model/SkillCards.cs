namespace Kentops.Bff.Domain.Model;

/// <summary>
/// Skill card header (table skill_cards). One row per card id; the status, version and approval fields describe the
/// latest version. The full card of every version lives in <see cref="SkillCardVersion"/>.
/// </summary>
public sealed class SkillCard
{
    public string Id { get; set; } = string.Empty;
    public int LatestVersion { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Team { get; set; } = string.Empty;
    public string ServiceType { get; set; } = string.Empty;
    public string CreatedBy { get; set; } = string.Empty;
    public Guid? SourceIncidentId { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public List<SkillCardVersion> Versions { get; set; } = new();
}

/// <summary>
/// One version of a skill card (table skill_card_versions). <see cref="Body"/> is the card JSON (jsonb) with the
/// BFF-owned fields set. <see cref="Revision"/> counts operator edits of a draft version.
/// </summary>
public sealed class SkillCardVersion
{
    public string CardId { get; set; } = string.Empty;
    public int Version { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public int Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public SkillCard? Card { get; set; }
}
