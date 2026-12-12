namespace Kentops.Bff.Domain.Model;

/// <summary>Team from contracts/topology.yaml (table teams). Seeded at startup.</summary>
public sealed class Team
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

/// <summary>
/// Service from contracts/topology.yaml (table services). <see cref="Id"/> is the OTel service.name, so it is also the
/// value the agents and alerts use in their `service` fields.
/// </summary>
public sealed class Service
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Namespace { get; set; } = "demo-city";
    public string TeamId { get; set; } = string.Empty;
    public ServiceType ServiceType { get; set; }
    public string? Language { get; set; }
    public string? Runtime { get; set; }
    public bool Synthetic { get; set; }
    public bool Placeholder { get; set; }
    public List<string> DependsOn { get; set; } = new();
    public List<string> ExternalDependencies { get; set; } = new();
    public List<string> SharedInfra { get; set; } = new();
}

/// <summary>Deployment event (table deployments): Argo CD, chaos fallback or a manual entry.</summary>
public sealed class Deployment
{
    public Guid Id { get; set; }
    public string Service { get; set; } = string.Empty;
    public string ImageTag { get; set; } = string.Empty;
    public string? PreviousImageTag { get; set; }
    public string? Revision { get; set; }
    public DateTimeOffset DeployedAt { get; set; }
    public DeploymentSource Source { get; set; }
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Masked evidence item attached to an incident (table evidence_items). Excerpts arrive already PII-masked.</summary>
public sealed class EvidenceItem
{
    public Guid Id { get; set; }
    public Guid IncidentId { get; set; }

    /// <summary>Agent-assigned id (`evidenceId`), unique per incident.</summary>
    public string EvidenceId { get; set; } = string.Empty;
    public EvidenceKind Kind { get; set; }
    public string Source { get; set; } = string.Empty;
    public string? Query { get; set; }
    public string Excerpt { get; set; } = string.Empty;
    public int? PiiMaskedCount { get; set; }
    public DateTimeOffset Ts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>One suggested remediation step (stored inside suggestions.steps as jsonb).</summary>
public sealed record SuggestionStep(int Order, string TitleTr, string? Guard);

/// <summary>A similar skill card returned with a suggestion (stored inside suggestions.similar_skill_cards as jsonb).</summary>
public sealed record SimilarSkillCard(string Id, string? Title, string Team, double Score);

/// <summary>Suggestion set for an incident (table suggestions).</summary>
public sealed class Suggestion
{
    public Guid Id { get; set; }
    public Guid IncidentId { get; set; }
    public List<SuggestionStep> Steps { get; set; } = new();
    public List<string> RunbookIds { get; set; } = new();
    public List<SimilarSkillCard> SimilarSkillCards { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>Fix PR opened by the suggestion agent in Gitea (table fix_prs). (repo, number) is unique.</summary>
public sealed class FixPr
{
    public Guid Id { get; set; }
    public Guid IncidentId { get; set; }
    public string Repo { get; set; } = string.Empty;
    public int Number { get; set; }
    public string Url { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Service { get; set; }
    public string ChangeSummary { get; set; } = string.Empty;
    public FixPrKind Kind { get; set; }
    public FixPrStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>When the PR was merged (Gitea `merged_at`, else the webhook arrival time). Null while not merged.</summary>
    public DateTimeOffset? MergedAt { get; set; }

    /// <summary>Gitea login of the human who merged the PR (`merged_by.login`). Null while not merged or when Gitea sent none.</summary>
    public string? Approver { get; set; }

    public string? IdempotencyKey { get; set; }
}

/// <summary>Postmortem draft (Markdown) for an incident (table postmortems).</summary>
public sealed class Postmortem
{
    public Guid Id { get; set; }
    public Guid IncidentId { get; set; }
    public string Markdown { get; set; } = string.Empty;
    public string? AgentRunId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>Operator feedback on an analysis (table feedback). Written by the /bff surface; not exposed on /internal.</summary>
public sealed class Feedback
{
    public Guid Id { get; set; }
    public Guid IncidentId { get; set; }
    public Guid? AnalysisId { get; set; }
    public string Verdict { get; set; } = string.Empty;
    public string? Comment { get; set; }
    public string Operator { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Operator chat session (table chat_sessions). <see cref="Id"/> is the sessionId path value.</summary>
public sealed class ChatSession
{
    public string Id { get; set; } = string.Empty;
    public Guid? IncidentId { get; set; }
    public string? Team { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One message of a chat session (table chat_messages). The AI answer is stored with Role "assistant".</summary>
public sealed class ChatMessage
{
    public Guid Id { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? Model { get; set; }
    public int? Tokens { get; set; }
    public int? LatencyMs { get; set; }
    public Guid? IncidentId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>One step of an agent run (stored inside agent_runs.steps as jsonb).</summary>
public sealed record AgentRunStep(string Name, int? DurationMs, int? Findings);

/// <summary>Agent run record (table agent_runs). Token and GPU counts come from the model gateway, not from here.</summary>
public sealed class AgentRun
{
    public string Id { get; set; } = string.Empty;
    public string Agent { get; set; } = string.Empty;
    public string Task { get; set; } = string.Empty;
    public Guid? IncidentId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public int DurationMs { get; set; }
    public AgentOutcome Outcome { get; set; }
    public List<AgentRunStep> Steps { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>Periodic KPI value (table kpi_snapshots). Team null means city-wide.</summary>
public sealed class KpiSnapshot
{
    public long Id { get; set; }
    public DateTimeOffset Ts { get; set; }
    public string Metric { get; set; } = string.Empty;
    public string? Team { get; set; }
    public double Value { get; set; }
}

/// <summary>
/// Chaos ground truth of an alert (table alert_ground_truth). BFF only: never returned by /internal or /bff, never put on
/// a stream.
/// </summary>
public sealed class AlertGroundTruth
{
    public Guid AlertId { get; set; }
    public string ScenarioId { get; set; } = string.Empty;
    public DateTimeOffset RecordedAt { get; set; }
}
