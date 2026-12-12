using System.Text.Json.Nodes;
using Kentops.Bff.Auth;
using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Kentops.Bff.Endpoints;

/// <summary>
/// Skill cards and knowledge reindex: /internal/skill-cards, /internal/knowledge/reindex (token protected) and the
/// operator surface /bff/skill-cards*. Operator writes need the X-KentOps-Role: operator header (403 otherwise).
/// </summary>
public static class KnowledgeEndpoints
{
    private const string RoleHeader = "X-KentOps-Role";
    private const string TeamHeader = "X-KentOps-Team";

    public static IEndpointRouteBuilder MapKnowledgeEndpoints(this IEndpointRouteBuilder app)
    {
        var secured = app.MapGroup("/internal").WithTags("Internal").AddEndpointFilter<InternalTokenFilter>();

        secured.MapPost("/skill-cards", CreateSkillCardDraftAsync)
            .WithName("createSkillCardDraft")
            .WithSummary(
                "Store a skill card draft. status MUST be draft; approval is a human action in the BFF. Publishes skillcard.drafted "
                + "when the card has a source incident. Idempotent on (id, version): the same body returns 200, a different one 409.")
            .Produces<JsonNode>(StatusCodes.Status201Created)
            .Produces<JsonNode>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        secured.MapPost("/knowledge/reindex", ReindexKnowledgeAsync)
            .WithName("reindexKnowledge")
            .WithSummary("Chunk and embed docs/knowledge (runbooks, alert rules, postmortems) via the model gateway. Idempotent.")
            .Produces(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        var bff = app.MapGroup("/bff/skill-cards").WithTags("AI");

        bff.MapGet("", ListSkillCardsAsync)
            .WithName("listSkillCards")
            .WithSummary("Skill cards with usage statistics. Everybody sees every card.")
            .Produces<IReadOnlyList<SkillCardSummaryDto>>()
            .ProducesValidationProblem();

        bff.MapGet("/{id}", GetSkillCardAsync)
            .WithName("getSkillCard")
            .Produces<SkillCardDetailDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        bff.MapPut("/{id}", UpdateSkillCardDraftAsync)
            .WithName("updateSkillCard")
            .WithSummary("Operator edits a draft card (only status draft).")
            .Produces<SkillCardDetailDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        bff.MapPost("/{id}/approve", ApproveSkillCardAsync)
            .WithName("approveSkillCard")
            .WithSummary("Approve a draft (embeds it into the knowledge base, emits skillcard.approved).")
            .Produces<SkillCardDetailDto>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        bff.MapPost("/{id}/reject", RejectSkillCardAsync)
            .WithName("rejectSkillCard")
            .Produces<SkillCardDetailDto>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        return app;
    }

    private static async Task<Results<Created<JsonNode>, Ok<JsonNode>>> CreateSkillCardDraftAsync(
        [FromBody] JsonNode? card,
        SkillCardService skillCards,
        CancellationToken cancellationToken)
    {
        var result = await skillCards.CreateDraftAsync(card, cancellationToken);
        var id = result.Value["id"]!.GetValue<string>();
        return result.Created
            ? TypedResults.Created($"/bff/skill-cards/{id}", result.Value)
            : TypedResults.Ok(result.Value);
    }

    private static async Task<Accepted<ReindexResponseDto>> ReindexKnowledgeAsync(
        KnowledgeIndexer indexer,
        CancellationToken cancellationToken)
    {
        var result = await indexer.ReindexAsync(cancellationToken);
        return TypedResults.Accepted((string?)null, new ReindexResponseDto(result.Chunks));
    }

    private static async Task<Ok<IReadOnlyList<SkillCardSummaryDto>>> ListSkillCardsAsync(
        string? status,
        string? team,
        string? service,
        SkillCardService skillCards,
        CancellationToken cancellationToken)
    {
        if (status is not null && !SkillCardStatus.All.Contains(status))
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["status"] = [$"status must be one of: {string.Join(", ", SkillCardStatus.All)}."],
            });
        }
        return TypedResults.Ok(await skillCards.ListAsync(status, team, service, cancellationToken));
    }

    private static async Task<Ok<SkillCardDetailDto>> GetSkillCardAsync(
        string id,
        SkillCardService skillCards,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await skillCards.GetAsync(id, cancellationToken));

    private static async Task<Ok<SkillCardDetailDto>> UpdateSkillCardDraftAsync(
        string id,
        [FromBody] JsonNode? card,
        [FromHeader(Name = RoleHeader)] string? role,
        SkillCardService skillCards,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await skillCards.UpdateDraftAsync(id, card, role, cancellationToken));

    private static async Task<Ok<SkillCardDetailDto>> ApproveSkillCardAsync(
        string id,
        [FromHeader(Name = RoleHeader)] string? role,
        [FromHeader(Name = TeamHeader)] string? team,
        SkillCardService skillCards,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await skillCards.ApproveAsync(id, role, team, cancellationToken));

    private static async Task<Ok<SkillCardDetailDto>> RejectSkillCardAsync(
        string id,
        [FromHeader(Name = RoleHeader)] string? role,
        SkillCardService skillCards,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await skillCards.RejectAsync(id, role, cancellationToken));

    /// <summary>Body of the 202 answer of POST /internal/knowledge/reindex.</summary>
    public sealed record ReindexResponseDto(int Chunks);
}
