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
/// Write endpoints honour an optional X-Idempotency-Key: a repeated key returns the stored resource with 200, writes
/// nothing and publishes nothing.
/// </summary>
public static class InternalEndpoints
{
    private const string IdempotencyHeader = "X-Idempotency-Key";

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
            .WithSummary("List incidents (newest first), optionally filtered by status and by since (updatedAt >= since).")
            .Produces<IReadOnlyList<IncidentDto>>()
            .ProducesValidationProblem();

        secured.MapPost("/incidents", CreateIncidentAsync)
            .WithName("createIncident")
            .WithSummary(
                "Create an incident (monitoring agent). Publishes incident.created. Idempotent: the optional X-Idempotency-Key "
                + "header (or, without it, the alertIds + correlation.rule + correlation.windowSec bucket) is the dedupe key. "
                + "A repeated key returns the existing incident with 200 and publishes nothing; a new incident is 201.")
            .Produces<IncidentDto>(StatusCodes.Status201Created)
            .Produces<IncidentDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem();

        secured.MapGet("/incidents/{id:guid}", GetIncidentAsync)
            .WithName("getInternalIncident")
            .WithSummary("Incident state and linked alert ids (never raw evidence).")
            .Produces<IncidentDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        secured.MapPatch("/incidents/{id:guid}", PatchIncidentAsync)
            .WithName("patchIncident")
            .WithSummary(
                "Change status, severity or title. Publishes incident.updated, or incident.resolved when the status becomes "
                + "resolved. Invalid status transitions are 422; a request that changes nothing is 200 and publishes nothing.")
            .Produces<IncidentDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        secured.MapPost("/incidents/{id:guid}/alerts", AddAlertsAsync)
            .WithName("addIncidentAlerts")
            .WithSummary(
                "Attach alerts to an existing incident (200). Publishes `incident.updated` only when at least one alert is new; "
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

        secured.MapPost("/incidents/{id:guid}/evidence", AddEvidenceAsync)
            .WithName("addIncidentEvidence")
            .WithSummary(
                "Store masked evidence items (1 to 100, body at most 64 KB). Excerpts must already be PII-masked. "
                + "A repeated evidenceId is 409.")
            .Produces<IReadOnlyList<EvidenceDto>>(StatusCodes.Status201Created)
            .Produces<IReadOnlyList<EvidenceDto>>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        secured.MapPost("/incidents/{id:guid}/suggestions", AddSuggestionsAsync)
            .WithName("addIncidentSuggestions")
            .WithSummary("Store suggestions (suggestion agent). Publishes suggestion.ready.")
            .Produces<SuggestionDto>(StatusCodes.Status201Created)
            .Produces<SuggestionDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        secured.MapPost("/incidents/{id:guid}/fix-prs", RegisterFixPrAsync)
            .WithName("registerFixPr")
            .WithSummary("Register a fix PR the suggestion agent opened in Gitea (status open). Publishes fixpr.opened.")
            .Produces<FixPrDto>(StatusCodes.Status201Created)
            .Produces<FixPrDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        secured.MapPost("/incidents/{id:guid}/postmortem", AddPostmortemAsync)
            .WithName("addPostmortem")
            .WithSummary("Store the postmortem draft (Markdown).")
            .Produces<PostmortemDto>(StatusCodes.Status201Created)
            .Produces<PostmortemDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        secured.MapPost("/deployments", CreateDeploymentAsync)
            .WithName("createDeployment")
            .WithSummary("Manual deployment event (chaos fallback, agents).")
            .Produces<DeploymentDto>(StatusCodes.Status201Created)
            .Produces<DeploymentDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem();

        secured.MapPost("/chat/{sessionId}/messages", PostChatAnswerAsync)
            .WithName("postChatAnswer")
            .WithSummary("AI answer for an operator chat session. Publishes chat.message when the session has an incident.")
            .Produces<ChatMessageDto>(StatusCodes.Status201Created)
            .Produces<ChatMessageDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        secured.MapPost("/agent-runs", RecordAgentRunAsync)
            .WithName("recordAgentRun")
            .WithSummary("Agent run record (steps, duration, outcome). Token and GPU counts come from the gateway.")
            .Produces<AgentRunDto>(StatusCodes.Status201Created)
            .Produces<AgentRunDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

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
        string? since,
        IncidentService incidents,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await incidents.ListAsync(StatusFilter.Parse(status), ParseSince(since), cancellationToken));

    private static async Task<Results<Created<IncidentDto>, Ok<IncidentDto>>> CreateIncidentAsync(
        CreateIncidentRequest request,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        IncidentService incidents,
        CancellationToken cancellationToken)
    {
        var result = await incidents.CreateAsync(request, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/incidents/{result.Incident.Id}", result.Incident)
            : TypedResults.Ok(result.Incident);
    }

    private static async Task<Ok<IncidentDto>> GetIncidentAsync(
        Guid id,
        IncidentService incidents,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await incidents.GetAsync(id, cancellationToken));

    private static async Task<Ok<IncidentDto>> PatchIncidentAsync(
        Guid id,
        PatchIncidentRequest request,
        IncidentService incidents,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await incidents.PatchAsync(id, request, cancellationToken));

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

    private static async Task<Results<Created<IReadOnlyList<EvidenceDto>>, Ok<IReadOnlyList<EvidenceDto>>>> AddEvidenceAsync(
        Guid id,
        [FromBody] List<CreateEvidenceRequest>? items,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        IncidentArtifactService artifacts,
        CancellationToken cancellationToken)
    {
        var result = await artifacts.AddEvidenceAsync(id, items, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/incidents/{id}/evidence", result.Value)
            : TypedResults.Ok(result.Value);
    }

    private static async Task<Results<Created<SuggestionDto>, Ok<SuggestionDto>>> AddSuggestionsAsync(
        Guid id,
        CreateSuggestionRequest request,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        IncidentArtifactService artifacts,
        CancellationToken cancellationToken)
    {
        var result = await artifacts.AddSuggestionsAsync(id, request, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/incidents/{id}/suggestions", result.Value)
            : TypedResults.Ok(result.Value);
    }

    private static async Task<Results<Created<FixPrDto>, Ok<FixPrDto>>> RegisterFixPrAsync(
        Guid id,
        CreateFixPrRequest request,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        IncidentArtifactService artifacts,
        CancellationToken cancellationToken)
    {
        var result = await artifacts.RegisterFixPrAsync(id, request, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/incidents/{id}/fix-prs/{result.Value.Id}", result.Value)
            : TypedResults.Ok(result.Value);
    }

    private static async Task<Results<Created<PostmortemDto>, Ok<PostmortemDto>>> AddPostmortemAsync(
        Guid id,
        CreatePostmortemRequest request,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        IncidentArtifactService artifacts,
        CancellationToken cancellationToken)
    {
        var result = await artifacts.AddPostmortemAsync(id, request, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/incidents/{id}/postmortem", result.Value)
            : TypedResults.Ok(result.Value);
    }

    private static async Task<Results<Created<DeploymentDto>, Ok<DeploymentDto>>> CreateDeploymentAsync(
        CreateDeploymentRequest request,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        OpsRecordService records,
        CancellationToken cancellationToken)
    {
        var result = await records.CreateDeploymentAsync(request, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/deployments/{result.Value.Id}", result.Value)
            : TypedResults.Ok(result.Value);
    }

    private static async Task<Results<Created<ChatMessageDto>, Ok<ChatMessageDto>>> PostChatAnswerAsync(
        string sessionId,
        ChatAnswerRequest request,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        OpsRecordService records,
        CancellationToken cancellationToken)
    {
        var result = await records.PostChatAnswerAsync(sessionId, request, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/chat/{sessionId}/messages/{result.Value.Id}", result.Value)
            : TypedResults.Ok(result.Value);
    }

    private static async Task<Results<Created<AgentRunDto>, Ok<AgentRunDto>>> RecordAgentRunAsync(
        CreateAgentRunRequest request,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        OpsRecordService records,
        CancellationToken cancellationToken)
    {
        var result = await records.RecordAgentRunAsync(request, idempotencyKey, cancellationToken);
        return result.Created
            ? TypedResults.Created($"/internal/agent-runs/{result.Value.Id}", result.Value)
            : TypedResults.Ok(result.Value);
    }

    /// <summary>Parses the ?since= value (RFC 3339). Invalid values are a 400.</summary>
    private static DateTimeOffset? ParseSince(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        if (!DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var since))
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["since"] = ["since must be an RFC 3339 date-time."],
            });
        }
        return since.ToUniversalTime();
    }
}
