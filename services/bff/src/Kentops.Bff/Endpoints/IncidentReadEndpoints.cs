using Kentops.Bff.Auth;
using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kentops.Bff.Endpoints;

/// <summary>
/// /bff read surface of incidents (list, detail, timeline, evidence, suggestions, feedback), the Grafana alert resolver,
/// fix PRs and operator chat. Contract: contracts/bff-api.openapi.yaml. Errors are problem+json via ApiException.
/// </summary>
public static class IncidentReadEndpoints
{
    public static IEndpointRouteBuilder MapIncidentReadEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/bff").WithTags("BFF");

        group.MapGet("/incidents", ListIncidentsAsync)
            .WithName("listBffIncidents")
            .WithSummary("Incidents, newest first. Optional status, team, service, severity filters and limit.")
            .Produces<IReadOnlyList<BffIncidentSummaryDto>>();

        group.MapGet("/incidents/{id:guid}", GetIncidentAsync)
            .WithName("getIncident")
            .WithSummary("Incident detail with alerts and the v1 sections.")
            .Produces<BffIncidentDetailDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/incidents/{id:guid}/timeline", GetTimelineAsync)
            .WithName("getIncidentTimeline")
            .WithSummary("Timeline entries, oldest first.")
            .Produces<IReadOnlyList<BffTimelineEntryDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/incidents/{id:guid}/evidence", GetEvidenceAsync)
            .WithName("getIncidentEvidence")
            .WithSummary("Masked evidence items.")
            .Produces<IReadOnlyList<BffEvidenceItemDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/incidents/{id:guid}/suggestions", GetSuggestionAsync)
            .WithName("getIncidentSuggestions")
            .WithSummary("Latest suggestion set. 404 when the incident is unknown or has none.")
            .Produces<SuggestionDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/incidents/{id:guid}/feedback", PostFeedbackAsync)
            .WithName("postIncidentFeedback")
            .WithSummary("Operator feedback on the AI analysis (correct, wrong, corrected).")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/alerts/{fingerprint}/incident", ResolveAlertIncidentAsync)
            .WithName("resolveAlertIncident")
            .WithSummary("Grafana link resolver: the latest incident an alert with this fingerprint belongs to.")
            .Produces<BffAlertIncidentRefDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/fix-prs", ListFixPrsAsync)
            .WithName("listFixPrs")
            .WithSummary("AI fix pull requests, newest first.")
            .Produces<IReadOnlyList<BffFixPrDto>>();

        group.MapPost("/chat/sessions", CreateChatSessionAsync)
            .WithName("createChatSession")
            .WithSummary("Creates an operator chat session, optionally linked to an incident.")
            .Produces<BffChatSessionDto>(StatusCodes.Status201Created);

        group.MapPost("/chat/sessions/{id}/messages", PostChatMessageAsync)
            .WithName("postChatMessage")
            .WithSummary("Asks the AI. Queued on agent.tasks (chat.request); the answer arrives as chatMessage.")
            .Produces<BffChatMessageDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/chat/sessions/{id}/messages", ListChatMessagesAsync)
            .WithName("listChatMessages")
            .WithSummary("Messages of a chat session, oldest first.")
            .Produces<IReadOnlyList<BffChatMessageDto>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<Ok<IReadOnlyList<BffIncidentSummaryDto>>> ListIncidentsAsync(
        string? status,
        string? team,
        string? service,
        string? severity,
        int? limit,
        KentOpsDbContext db,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = limit ?? IncidentReadService.DefaultLimit;
        if (effectiveLimit is < 1 or > IncidentReadService.MaxLimit)
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["limit"] = [$"limit must be between 1 and {IncidentReadService.MaxLimit}."],
            });
        }

        var filter = new IncidentListFilter(
            Team: Trimmed(team),
            Service: Trimmed(service),
            Status: StatusFilter.Parse(status),
            Severity: IncidentReadService.ParseSeverity(severity),
            Limit: effectiveLimit);
        var items = await new IncidentReadService(db).ListAsync(filter, cancellationToken);
        return TypedResults.Ok(items);
    }

    private static async Task<Ok<BffIncidentDetailDto>> GetIncidentAsync(Guid id, KentOpsDbContext db, CancellationToken cancellationToken) =>
        TypedResults.Ok(await new IncidentReadService(db).GetAsync(id, cancellationToken) ?? throw ApiException.NotFound("Incident"));

    private static async Task<Ok<IReadOnlyList<BffTimelineEntryDto>>> GetTimelineAsync(Guid id, KentOpsDbContext db, CancellationToken cancellationToken) =>
        TypedResults.Ok(await new IncidentReadService(db).TimelineAsync(id, cancellationToken) ?? throw ApiException.NotFound("Incident"));

    private static async Task<Ok<IReadOnlyList<BffEvidenceItemDto>>> GetEvidenceAsync(Guid id, KentOpsDbContext db, CancellationToken cancellationToken) =>
        TypedResults.Ok(await new IncidentReadService(db).EvidenceAsync(id, cancellationToken) ?? throw ApiException.NotFound("Incident"));

    private static async Task<Ok<SuggestionDto>> GetSuggestionAsync(Guid id, KentOpsDbContext db, CancellationToken cancellationToken) =>
        TypedResults.Ok(await new IncidentReadService(db).SuggestionAsync(id, cancellationToken) ?? throw ApiException.NotFound("Suggestion"));

    private static async Task<NoContent> PostFeedbackAsync(
        Guid id,
        BffFeedbackRequest? body,
        HttpRequest request,
        KentOpsDbContext db,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        await new OperatorService(db, clock).SubmitFeedbackAsync(id, body, DemoHeaders.Actor(request.Headers), cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BffAlertIncidentRefDto>> ResolveAlertIncidentAsync(string fingerprint, KentOpsDbContext db, CancellationToken cancellationToken) =>
        TypedResults.Ok(await new IncidentReadService(db).ResolveAlertIncidentAsync(fingerprint, cancellationToken)
            ?? throw ApiException.NotFound("Alert incident"));

    private static async Task<Ok<IReadOnlyList<BffFixPrDto>>> ListFixPrsAsync(
        string? state,
        string? service,
        Guid? incidentId,
        KentOpsDbContext db,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await new IncidentReadService(db).ListFixPrsAsync(
            IncidentReadService.ParseFixPrState(state),
            Trimmed(service),
            incidentId,
            cancellationToken));

    private static async Task<Created<BffChatSessionDto>> CreateChatSessionAsync(
        BffCreateChatSessionRequest? body,
        HttpRequest request,
        KentOpsDbContext db,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var session = await new OperatorService(db, clock).CreateChatSessionAsync(
            body?.IncidentId,
            DemoHeaders.Value(request.Headers, DemoHeaders.TeamHeader),
            cancellationToken);
        return TypedResults.Created($"/bff/chat/sessions/{session.Id}", session);
    }

    private static async Task<Accepted<BffChatMessageDto>> PostChatMessageAsync(
        string id,
        BffChatMessageRequest? body,
        KentOpsDbContext db,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var message = await new OperatorService(db, clock).PostChatMessageAsync(id, body, cancellationToken);
        return TypedResults.Accepted((string?)null, message);
    }

    private static async Task<Ok<IReadOnlyList<BffChatMessageDto>>> ListChatMessagesAsync(string id, KentOpsDbContext db, TimeProvider clock, CancellationToken cancellationToken) =>
        TypedResults.Ok(await new OperatorService(db, clock).ListChatMessagesAsync(id, cancellationToken));

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
