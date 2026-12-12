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
