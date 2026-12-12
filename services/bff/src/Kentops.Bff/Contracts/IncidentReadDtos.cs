using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Contracts;

// ---- /bff/incidents v1 read models (bff-api.openapi.yaml). Kept apart from the v0 records in Dtos.cs. ----

/// <summary>Latest analysis as the web UI sees it (AnalysisView: v0 fields plus optional v1 fields).</summary>
public sealed record BffAnalysisViewDto(
    Guid Id,
    string Hypothesis,
    string PlainSummaryTr,
    double Confidence,
    bool NeedsReview,
    string Model,
    DateTimeOffset CreatedAt,
    string? RootCauseCategory,
    IReadOnlyList<string> EvidenceIds,
    string? AgentRunId);

/// <summary>IncidentSummary: v0 required fields plus the v1 optional ones the BFF can fill from stored data.</summary>
public record BffIncidentSummaryDto(
    Guid Id,
    int Number,
    string DisplayId,
    IncidentStatus Status,
    string Title,
    string Team,
    IReadOnlyList<string> Services,
    Severity Severity,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ResolvedAt,
    BffAnalysisViewDto? LatestAnalysis,
    string? SummaryTr,
    int? UsersAffected,
    int AlertCount,
    string? FixPrState);

/// <summary>IncidentDetail: summary, alerts (required) and the v1 optional sections.</summary>
public sealed record BffIncidentDetailDto(
    Guid Id,
    int Number,
    string DisplayId,
    IncidentStatus Status,
    string Title,
    string Team,
    IReadOnlyList<string> Services,
    Severity Severity,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ResolvedAt,
    BffAnalysisViewDto? LatestAnalysis,
    string? SummaryTr,
    int? UsersAffected,
    int AlertCount,
    string? FixPrState,
    IReadOnlyList<AlertViewDto> Alerts,
    IReadOnlyList<BffServiceRefDto> AffectedServices,
    IReadOnlyList<BffEvidenceItemDto> Evidence,
    IReadOnlyList<BffTimelineEntryDto> Timeline,
    SuggestionDto? Suggestion,
    IReadOnlyList<BffFixPrDto> FixPrs,
    string? PostmortemMarkdown,
    double? MttrMinutes) : BffIncidentSummaryDto(
        Id, Number, DisplayId, Status, Title, Team, Services, Severity, CreatedAt, UpdatedAt, ResolvedAt,
        LatestAnalysis, SummaryTr, UsersAffected, AlertCount, FixPrState);

public sealed record BffServiceRefDto(string Id, string DisplayName, string Status);

/// <summary>EvidenceItem (masked). GrafanaUrl is not stored yet, so it is always null.</summary>
public sealed record BffEvidenceItemDto(
    string Id,
    string Kind,
    string Source,
    string? Query,
    string? Excerpt,
    DateTimeOffset Ts,
    string? GrafanaUrl);

/// <summary>TimelineEntry. Type and actor values are the contract enums in wire form.</summary>
public sealed record BffTimelineEntryDto(
    DateTimeOffset Ts,
    string Type,
    string TitleTr,
    string? DetailTr,
    string Actor);

/// <summary>FixPr (read model). State is the public value: waiting, merged or closed.</summary>
public sealed record BffFixPrDto(
    Guid Id,
    int Number,
    string Title,
    string Repo,
    string Branch,
    string Kind,
    string Service,
    string Team,
    Guid IncidentId,
    int? IncidentNumber,
    string State,
    string? Approver,
    string Url,
    string? ChangeSummary,
    DateTimeOffset CreatedAt,
    DateTimeOffset? MergedAt,
    DateTimeOffset? ClosedAt,
    DateTimeOffset? SyncedAt);

public sealed record BffFeedbackRequest(string? Verdict, string? Note);

public sealed record BffAlertIncidentRefDto(Guid IncidentId, int Number);

// ---- /bff/chat ----

public sealed record BffCreateChatSessionRequest(Guid? IncidentId);

public sealed record BffChatSessionDto(string Id, Guid? IncidentId, DateTimeOffset CreatedAt);

public sealed record BffChatUsageDto(string? Model, int? Tokens, int? LatencyMs);

public sealed record BffChatMessageDto(
    Guid Id,
    string SessionId,
    string Role,
    string Text,
    DateTimeOffset CreatedAt,
    BffChatUsageDto? Usage);

public sealed record BffChatMessageRequest(string? Text);
