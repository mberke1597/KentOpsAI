using Kentops.Bff.Auth;
using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Kentops.Bff.Endpoints;

/// <summary>
/// Cluster-internal API (/internal/*). Never routed by ingress. Every call is audited by InternalAuditMiddleware.
/// The X-KentOps-Internal-Token check applies to all endpoints except the Alertmanager webhook.
/// </summary>
public static class InternalEndpoints
{
    public static IEndpointRouteBuilder MapInternalEndpoints(this IEndpointRouteBuilder app)
    {
        // Alertmanager cannot send custom headers: protected by NetworkPolicy only (v0).
        var open = app.MapGroup("/internal").WithTags("Internal");
        open.MapPost("/alerts/alertmanager", ReceiveAlertmanagerAsync)
            .WithName("receiveAlertmanagerWebhook")
            .WithSummary("Alertmanager webhook (version 4 payload).")
            .Produces<AcceptedDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem();

        var secured = app.MapGroup("/internal").WithTags("Internal").AddEndpointFilter<InternalTokenFilter>();

        secured.MapGet("/incidents", ListIncidentsAsync)
            .WithName("listIncidents")
            .WithSummary("List incidents (newest first), optionally filtered by status.")
            .Produces<IReadOnlyList<IncidentDto>>();

        secured.MapPost("/incidents", CreateIncidentAsync)
            .WithName("createIncident")
            .WithSummary(
                "Create an incident (monitoring agent). Publishes incident.created. Idempotent: the optional X-Idempotency-Key "
                + "header (or, without it, the alertIds + correlation.rule + correlation.windowSec bucket) is the dedupe key. "
                + "A repeated key returns the existing incident with 200 and publishes nothing; a new incident is 201.")
            .Produces<IncidentDto>(StatusCodes.Status201Created)
            .Produces<IncidentDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem();

        secured.MapPost("/incidents/{id:guid}/alerts", AddAlertsAsync)
            .WithName("addIncidentAlerts")
            .WithSummary(
                "Attach alerts to an existing incident (200). Publishes incident.updated only when at least one alert is new; "
                + "alerts that are already linked are a no-op, so repeating the call publishes nothing.")
            .Produces<IncidentDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        secured.MapPost("/incidents/{id:guid}/analysis", AddAnalysisAsync)
            .WithName("addIncidentAnalysis")
            .WithSummary("Store a root-cause analysis (monitoring agent). Publishes analysis.ready.")
            .Produces<AnalysisDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<Accepted<AcceptedDto>> ReceiveAlertmanagerAsync(
        AlertmanagerWebhook webhook,
        AlertIngestService ingest,
        CancellationToken cancellationToken)
    {
        var accepted = await ingest.IngestAsync(webhook, cancellationToken);
        return TypedResults.Accepted((string?)null, new AcceptedDto(accepted));
    }

    private static async Task<Ok<IReadOnlyList<IncidentDto>>> ListIncidentsAsync(
        string? status,
        IncidentService incidents,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await incidents.ListAsync(StatusFilter.Parse(status), cancellationToken));

    private static async Task<Results<Created<IncidentDto>, Ok<IncidentDto>>> CreateIncidentAsync(
        CreateIncidentRequest request,
        [FromHeader(Name = "X-Idempotency-Key")] string? idempotencyKey,
        IncidentService incidents,
        CancellationToken cancellationToken)
    {
        var result = await incidents.CreateAsync(request, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/incidents/{result.Incident.Id}", result.Incident)
            : TypedResults.Ok(result.Incident);
    }

    private static async Task<Ok<IncidentDto>> AddAlertsAsync(
        Guid id,
        AddAlertsRequest request,
        IncidentService incidents,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await incidents.AddAlertsAsync(id, request, cancellationToken));

    private static async Task<Created<AnalysisDto>> AddAnalysisAsync(
        Guid id,
        CreateAnalysisRequest request,
        IncidentService incidents,
        CancellationToken cancellationToken)
    {
        var analysis = await incidents.AddAnalysisAsync(id, request, cancellationToken);
        return TypedResults.Created($"/internal/incidents/{id}/analysis", analysis);
    }
}
