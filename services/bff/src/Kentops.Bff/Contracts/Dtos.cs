using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Contracts;

// ---- /internal/alerts/alertmanager (Alertmanager webhook v4, only the fields the BFF reads) ----

public sealed record AlertmanagerWebhook(
    string? Version,
    string? Status,
    string? Receiver,
    string? GroupKey,
    List<AlertmanagerAlert>? Alerts);

public sealed record AlertmanagerAlert(
    string? Status,
    Dictionary<string, string>? Labels,
    Dictionary<string, string>? Annotations,
    DateTimeOffset? StartsAt,
    DateTimeOffset? EndsAt,
    string? GeneratorURL,
    string? Fingerprint);

public sealed record AcceptedDto(int Accepted);

// ---- /internal/incidents ----

public sealed record CreateIncidentRequest(
    string? Title,
    string? Team,
    List<string>? Services,
    List<Guid>? AlertIds,
    Severity? Severity,
    Correlation? Correlation);

public sealed record AddAlertsRequest(List<Guid>? AlertIds);

public sealed record CreateAnalysisRequest(
    string? Hypothesis,
    string? PlainSummaryTr,
    double? Confidence,
    bool? NeedsReview,
    List<string>? EvidenceIds,
    string? Model,
    string? AgentRunId);

public sealed record IncidentDto(
    Guid Id,
    int Number,
    IncidentStatus Status,
    string Title,
    string Team,
    IReadOnlyList<string> Services,
    Severity Severity,
    IReadOnlyList<Guid> AlertIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AnalysisDto(
    Guid Id,
    Guid IncidentId,
    string Hypothesis,
    string PlainSummaryTr,
    double Confidence,
    bool NeedsReview,
    IReadOnlyList<string> EvidenceIds,
    string Model,
    string? AgentRunId,
    DateTimeOffset CreatedAt);

// ---- /internal/incidents/{id} (PATCH) ----

public sealed record PatchIncidentRequest(IncidentStatus? Status, Severity? Severity, string? Title);

// ---- /internal/deployments ----

public sealed record CreateDeploymentRequest(
    string? Service,
    string? ImageTag,
    string? PreviousImageTag,
    string? Revision,
    DateTimeOffset? DeployedAt,
    DeploymentSource? Source);

public sealed record DeploymentDto(
    Guid Id,
    string Service,
    string ImageTag,
    string? PreviousImageTag,
    string? Revision,
    DateTimeOffset DeployedAt,
    DeploymentSource Source);

// ---- /internal/incidents/{id}/evidence ----

public sealed record CreateEvidenceRequest(
    string? EvidenceId,
    EvidenceKind? Kind,
    string? Source,
    string? Query,
    string? Excerpt,
    int? PiiMaskedCount,
    DateTimeOffset? Ts);

public sealed record EvidenceDto(
    string EvidenceId,
    EvidenceKind Kind,
    string Source,
    string? Query,
    string Excerpt,
    int? PiiMaskedCount,
    DateTimeOffset Ts,
    Guid IncidentId);

// ---- /internal/incidents/{id}/suggestions ----

public sealed record CreateSuggestionRequest(
    List<SuggestionStepRequest>? Steps,
    List<string>? RunbookIds,
    List<SimilarSkillCardRequest>? SimilarSkillCards);

public sealed record SuggestionStepRequest(int? Order, string? TitleTr, string? Guard);

public sealed record SimilarSkillCardRequest(string? Id, string? Title, string? Team, double? Score);

public sealed record SuggestionDto(
    Guid Id,
    Guid IncidentId,
    IReadOnlyList<SuggestionStep> Steps,
    IReadOnlyList<string> RunbookIds,
    IReadOnlyList<SimilarSkillCard> SimilarSkillCards,
    DateTimeOffset CreatedAt);

// ---- /internal/incidents/{id}/fix-prs ----

public sealed record CreateFixPrRequest(
    string? Repo,
    int? Number,
    string? Url,
    string? Branch,
    string? Title,
    string? Service,
    string? ChangeSummary,
    FixPrKind? Kind);

public sealed record FixPrDto(
    Guid Id,
    Guid IncidentId,
    string Repo,
    int Number,
    string Url,
    string Branch,
    string? Title,
    string? Service,
    string ChangeSummary,
    FixPrKind Kind,
    FixPrStatus Status,
    DateTimeOffset CreatedAt);

// ---- /internal/incidents/{id}/postmortem ----

public sealed record CreatePostmortemRequest(string? Markdown, string? AgentRunId);

public sealed record PostmortemDto(Guid Id, Guid IncidentId, string Markdown, string? AgentRunId, DateTimeOffset CreatedAt);

// ---- /internal/chat/{sessionId}/messages ----

public sealed record ChatAnswerRequest(string? Text, string? Model, int? Tokens, int? LatencyMs, Guid? IncidentId);

public sealed record ChatMessageDto(
    Guid Id,
    string SessionId,
    string Role,
    string Text,
    string? Model,
    int? Tokens,
    int? LatencyMs,
    Guid? IncidentId,
    DateTimeOffset CreatedAt);

// ---- /internal/agent-runs ----

public sealed record CreateAgentRunRequest(
    string? Agent,
    string? Task,
    Guid? IncidentId,
    DateTimeOffset? StartedAt,
    int? DurationMs,
    AgentOutcome? Outcome,
    List<AgentRunStepRequest>? Steps);

public sealed record AgentRunStepRequest(string? Name, int? DurationMs, int? Findings);

public sealed record AgentRunDto(
    string Id,
    string Agent,
    string Task,
    Guid? IncidentId,
    DateTimeOffset StartedAt,
    int DurationMs,
    AgentOutcome Outcome,
    IReadOnlyList<AgentRunStep> Steps);

// ---- /bff/incidents (bff-api.openapi.yaml) ----

public sealed record AnalysisViewDto(
    Guid Id,
    string Hypothesis,
    string PlainSummaryTr,
    double Confidence,
    bool NeedsReview,
    string Model,
    DateTimeOffset CreatedAt);

public record IncidentSummaryDto(
    Guid Id,
    int Number,
    IncidentStatus Status,
    string Title,
    string Team,
    IReadOnlyList<string> Services,
    Severity Severity,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    AnalysisViewDto? LatestAnalysis);

public sealed record IncidentDetailDto(
    Guid Id,
    int Number,
    IncidentStatus Status,
    string Title,
    string Team,
    IReadOnlyList<string> Services,
    Severity Severity,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    AnalysisViewDto? LatestAnalysis,
    IReadOnlyList<AlertViewDto> Alerts) : IncidentSummaryDto(
        Id, Number, Status, Title, Team, Services, Severity, CreatedAt, UpdatedAt, LatestAnalysis);

public sealed record AlertViewDto(
    Guid AlertId,
    string Alertname,
    string Service,
    Severity Severity,
    AlertStatus Status,
    DateTimeOffset StartsAt,
    string? Summary);
