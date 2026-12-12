using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Services.Ops;

// Response shapes of the /bff read surface (contracts/bff-api.openapi.yaml). JSON is camelCase, enums lowercase.

public sealed record ServiceCountsDto(int Total, int Ok, int Warn, int Bad);

public sealed record UpCountsDto(int Up, int Partial, int Down);

public sealed record KpiValueDto(double? Value, double? Previous, string Unit);

public sealed record HeadlineKpisDto(
    KpiValueDto AlertToIncidentRatio,
    KpiValueDto MttrMinutes,
    KpiValueDto TimeToDetectMinutes,
    KpiValueDto AiResponseSeconds);

public sealed record LocalProofDto(double LocalModelRatio, int ExternalCalls);

public sealed record OverviewDto(
    DateTimeOffset GeneratedAt,
    string CityStatus,
    ServiceCountsDto ServiceCounts,
    UpCountsDto UpCounts,
    int OpenIncidents,
    IReadOnlyList<TeamDto> Teams,
    IReadOnlyList<OpsIncidentSummaryDto> ActiveIncidents,
    HeadlineKpisDto Kpis,
    LocalProofDto Local);

public sealed record UpInfoDto(string State, DateTimeOffset LastCheckAt, int? InstancesUp, int? InstancesTotal);

public sealed record DailyPointDto(DateOnly Date, double Value);

public sealed record AvailabilityDto(double Percent30d, IReadOnlyList<DailyPointDto> Daily);

public sealed record SeriesPointDto(DateTimeOffset Ts, double Value);

public sealed record HourlySeriesDto(double Now, string Unit, IReadOnlyList<SeriesPointDto> Hourly);

public sealed record ServiceRefDto(string Id, string DisplayName, string Status);

public record ServiceOverviewDto(
    string Id,
    string DisplayName,
    string Team,
    string? TeamDisplayName,
    string? Namespace,
    string ServiceType,
    string? Language,
    string? Runtime,
    bool Synthetic,
    string Status,
    UpInfoDto Up,
    AvailabilityDto Availability,
    HourlySeriesDto ErrorRate,
    HourlySeriesDto LatencyP95,
    int OpenIncidents,
    double? MttrMinutes,
    int UsersAffected,
    IReadOnlyList<ServiceRefDto> Uses,
    IReadOnlyList<ServiceRefDto> UsedBy,
    IReadOnlyList<string> ExternalDependencies);

public sealed record ServiceDetailDto(
    string Id,
    string DisplayName,
    string Team,
    string? TeamDisplayName,
    string? Namespace,
    string ServiceType,
    string? Language,
    string? Runtime,
    bool Synthetic,
    string Status,
    UpInfoDto Up,
    AvailabilityDto Availability,
    HourlySeriesDto ErrorRate,
    HourlySeriesDto LatencyP95,
    int OpenIncidents,
    double? MttrMinutes,
    int UsersAffected,
    IReadOnlyList<ServiceRefDto> Uses,
    IReadOnlyList<ServiceRefDto> UsedBy,
    IReadOnlyList<string> ExternalDependencies,
    IReadOnlyList<OpsIncidentSummaryDto> Incidents,
    IReadOnlyList<FixPrDto> FixPrs);

public sealed record MapFeatureCollectionDto(string Type, IReadOnlyList<MapFeatureDto> Features);

public sealed record MapFeatureDto(string Type, string Id, MapPointDto Geometry, MapFeaturePropertiesDto Properties);

/// <summary>GeoJSON point, coordinates are [longitude, latitude].</summary>
public sealed record MapPointDto(string Type, double[] Coordinates);

public sealed record MapFeaturePropertiesDto(
    string ServiceId, string Kind, string Name, string Status, IReadOnlyList<Guid> IncidentIds, string? Detail);

public sealed record TopologyNodeDto(string Id, string DisplayName, string Team, string ServiceType, string Status);

public sealed record TopologyEdgeDto(string From, string To);

public sealed record TopologyDto(IReadOnlyList<TopologyNodeDto> Nodes, IReadOnlyList<TopologyEdgeDto> Edges);

public sealed record TeamDto(
    string Id,
    string DisplayName,
    string Status,
    IReadOnlyList<string> ServiceIds,
    int OpenIncidents);

/// <summary>Incident as the dashboard lists it (v0 fields plus the v1 optional fields this surface can fill).</summary>
public sealed record OpsIncidentSummaryDto(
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
    AnalysisViewDto? LatestAnalysis,
    int AlertCount,
    string? FixPrState);

public sealed record FixPrDto(
    Guid Id,
    int Number,
    string Title,
    string Repo,
    string Branch,
    string Kind,
    string Service,
    string Team,
    Guid IncidentId,
    int IncidentNumber,
    string State,
    string Url,
    string? ChangeSummary,
    DateTimeOffset CreatedAt,
    DateTimeOffset? MergedAt,
    DateTimeOffset? ClosedAt);

public sealed record AgentStatusDto(
    string Id,
    string DisplayName,
    string Kind,
    string State,
    string? CurrentTask,
    DateTimeOffset? LastRunAt,
    int TasksHandled,
    double? SuccessRate,
    int? AvgLatencyMs);

public sealed record WeeklyKpiDto(
    DateOnly WeekStart,
    double? MttrMinutes,
    double? TimeToDetectMinutes,
    int IncidentCount,
    double? AiResponseSeconds);

public sealed record KpisDto(IReadOnlyList<WeeklyKpiDto> Weeks);

public sealed record AlarmThisWeekDto(int Opened, int ClosedByAi, int ClosedByTeam, int Open);

public sealed record AlarmWeekDto(DateOnly WeekStart, int Opened, int Closed);

public sealed record AlarmReductionDto(int Alerts, int Incidents, double? Ratio);

public sealed record AlarmStatsDto(AlarmThisWeekDto ThisWeek, IReadOnlyList<AlarmWeekDto> Weeks, AlarmReductionDto Reduction);

public sealed record AiModelDto(string Name, string Profile, string EmbeddingModel, bool Local);

public sealed record AiTokensDto(double Prompt, double Completion, double Total);

public sealed record AiCostDto(double Estimate, string Currency, double? PerIncident, string Method);

public sealed record AiBudgetDto(double LimitGpuSeconds, double UsedPercent);

public sealed record AiAgentUsageDto(string Agent, double Tokens, double GpuSeconds, double Requests);

public sealed record AiLocalDto(int ExternalCalls, int PiiMasked);

public sealed record AiUsageDto(
    string Range,
    AiModelDto Model,
    AiTokensDto Tokens,
    double Requests,
    double GpuSeconds,
    AiCostDto Cost,
    AiBudgetDto Budget,
    IReadOnlyList<AiAgentUsageDto> ByAgent,
    IReadOnlyList<SeriesPointDto> Hourly,
    AiLocalDto Local);

public sealed record SummaryItemDto(string Id, string Tone, string TextTr, Guid? IncidentId, string? ServiceId);

public sealed record ExecutiveSummaryDto(DateTimeOffset GeneratedAt, string GeneratedBy, IReadOnlyList<SummaryItemDto> Items);

/// <summary>Fix PR as the dashboard lists it. `approver` is not stored (no column), so it is not sent.</summary>
public static class FixPrStates
{
    public const string Waiting = "waiting";
    public const string Merged = "merged";
    public const string Closed = "closed";

    public static string From(FixPrStatus status) => status switch
    {
        FixPrStatus.Merged => Merged,
        FixPrStatus.Closed => Closed,
        _ => Waiting,
    };
}
