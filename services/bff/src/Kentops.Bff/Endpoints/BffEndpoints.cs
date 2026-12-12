using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kentops.Bff.Endpoints;

/// <summary>Public API for the web UI (/bff/*). Exposed through ingress at /bff.</summary>
public static class BffEndpoints
{
    public static IEndpointRouteBuilder MapBffEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/bff").WithTags("BFF");

        group.MapGet("/incidents", ListAsync)
            .WithName("listBffIncidents")
            .WithSummary("Incidents, newest first. Optional status filter.")
            .Produces<IReadOnlyList<IncidentSummaryDto>>();

        group.MapGet("/incidents/{id:guid}", GetAsync)
            .WithName("getIncident")
            .WithSummary("One incident with its alerts and latest analysis.")
            .Produces<IncidentDetailDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<Ok<IReadOnlyList<IncidentSummaryDto>>> ListAsync(
        string? status,
        BffQueries queries,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await queries.ListIncidentsAsync(StatusFilter.Parse(status), cancellationToken));

    private static async Task<Results<Ok<IncidentDetailDto>, ProblemHttpResult>> GetAsync(
        Guid id,
        BffQueries queries,
        CancellationToken cancellationToken)
    {
        var incident = await queries.GetIncidentAsync(id, cancellationToken);
        return incident is null
            ? TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found", detail: "Incident not found.")
            : TypedResults.Ok(incident);
    }
}
