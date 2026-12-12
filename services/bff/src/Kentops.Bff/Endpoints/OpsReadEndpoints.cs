using Kentops.Bff.Services;
using Kentops.Bff.Services.Ops;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kentops.Bff.Endpoints;

/// <summary>Executive dashboard read surface (/bff/overview, services, teams, agents, stats). Exposed through ingress at /bff.</summary>
public static class OpsReadEndpoints
{
    public const int DefaultWeeks = 8;
    public const int MaxWeeks = 26;

    public static IEndpointRouteBuilder MapOpsReadEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/bff").WithTags("BFF");

        group.MapGet("/overview", GetOverviewAsync)
            .WithName("getOverview")
            .WithSummary("Executive overview in one call: city health, teams, KPIs, active incidents.");

        group.MapGet("/summary", GetSummaryAsync)
            .WithName("getExecutiveSummary")
            .WithSummary("Server-generated executive summary sentences (Turkish, deterministic).");

        group.MapGet("/services", ListServicesAsync)
            .WithName("listServices")
            .WithSummary("All services with health, availability, error rate, latency and dependencies.");

        group.MapGet("/services/topology", GetTopologyAsync)
            .WithName("getTopology")
            .WithSummary("Dependency graph (nodes and edges) for the service map.");

        group.MapGet("/services/{id}", GetServiceAsync)
            .WithName("getService")
            .WithSummary("One service with its incidents and recent AI fix PRs.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/teams", ListTeamsAsync)
            .WithName("listTeams")
            .WithSummary("Teams with aggregated status.");

        group.MapGet("/agents", ListAgentsAsync)
            .WithName("listAgents")
            .WithSummary("Status of the AI agents.");

        group.MapGet("/map/features", GetMapFeaturesAsync)
            .WithName("getMapFeatures")
            .WithSummary("GeoJSON locations (car parks, metro stations, junctions) with the live status of the owning service.");

        group.MapGet("/stats/kpis", GetKpisAsync)
            .WithName("getKpis")
            .WithSummary("Weekly KPIs, oldest first, the last element is the current week.");

        group.MapGet("/stats/alarms", GetAlarmStatsAsync)
            .WithName("getAlarmStats")
            .WithSummary("Alarm statistics and alert to incident reduction.");

        group.MapGet("/stats/ai-usage", GetAiUsageAsync)
            .WithName("getAiUsage")
            .WithSummary("AI usage and notional cost, summarised from Prometheus. Local models only.");

        return app;
    }

    private static async Task<Ok<OverviewDto>> GetOverviewAsync(OpsReadService reads, CancellationToken cancellationToken) =>
        TypedResults.Ok(await reads.GetOverviewAsync(cancellationToken));

    private static async Task<Ok<ExecutiveSummaryDto>> GetSummaryAsync(OpsReadService reads, CancellationToken cancellationToken) =>
        TypedResults.Ok(await reads.GetSummaryAsync(cancellationToken));

    private static async Task<Ok<IReadOnlyList<ServiceOverviewDto>>> ListServicesAsync(
        string? team,
        string? status,
        bool? synthetic,
        OpsReadService reads,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await reads.ListServicesAsync(team, ParseStatus(status), synthetic, cancellationToken));

    private static async Task<Results<Ok<ServiceDetailDto>, ProblemHttpResult>> GetServiceAsync(
        string id,
        OpsReadService reads,
        CancellationToken cancellationToken)
    {
        var service = await reads.GetServiceAsync(id, cancellationToken);
        return service is null
            ? TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found", detail: "Service not found.")
            : TypedResults.Ok(service);
    }

    private static async Task<Ok<TopologyDto>> GetTopologyAsync(OpsReadService reads, CancellationToken cancellationToken) =>
        TypedResults.Ok(await reads.GetTopologyAsync(cancellationToken));

    private static async Task<Ok<IReadOnlyList<TeamDto>>> ListTeamsAsync(OpsReadService reads, CancellationToken cancellationToken) =>
        TypedResults.Ok(await reads.ListTeamsAsync(cancellationToken));

    private static async Task<Ok<IReadOnlyList<AgentStatusDto>>> ListAgentsAsync(OpsReadService reads, CancellationToken cancellationToken) =>
        TypedResults.Ok(await reads.ListAgentsAsync(cancellationToken));

    private static async Task<Ok<MapFeatureCollectionDto>> GetMapFeaturesAsync(MapFeaturesService map, CancellationToken cancellationToken) =>
        TypedResults.Ok(await map.GetAsync(cancellationToken));

    private static async Task<Ok<KpisDto>> GetKpisAsync(int? weeks, OpsStatsService stats, CancellationToken cancellationToken) =>
        TypedResults.Ok(await stats.GetKpisAsync(ParseWeeks(weeks), cancellationToken));

    private static async Task<Ok<AlarmStatsDto>> GetAlarmStatsAsync(int? weeks, OpsStatsService stats, CancellationToken cancellationToken) =>
        TypedResults.Ok(await stats.GetAlarmStatsAsync(ParseWeeks(weeks), cancellationToken));

    private static async Task<Ok<AiUsageDto>> GetAiUsageAsync(string? range, OpsStatsService stats, CancellationToken cancellationToken)
    {
        var value = string.IsNullOrWhiteSpace(range) ? "24h" : range.Trim();
        if (AiCost.WindowDays(value) is null)
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["range"] = ["range must be one of 24h, 7d, 30d."],
            });
        }

        return TypedResults.Ok(await stats.GetAiUsageAsync(value, cancellationToken));
    }

    private static int ParseWeeks(int? weeks)
    {
        var value = weeks ?? DefaultWeeks;
        if (value < 1 || value > MaxWeeks)
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["weeks"] = [$"weeks must be between 1 and {MaxWeeks}."],
            });
        }

        return value;
    }

    private static ServiceStatusFilter? ParseStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "ok" => ServiceStatusFilter.Ok,
            "warn" => ServiceStatusFilter.Warn,
            "bad" => ServiceStatusFilter.Bad,
            _ => throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["status"] = ["status must be one of ok, warn, bad."],
            }),
        };
    }
}
