using System.Net.Http.Json;
using Kentops.Bff.Domain.Json;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Services;
using Microsoft.AspNetCore.Http;

namespace Kentops.Bff.Knowledge;

/// <summary>
/// Calls POST /v1/embed of the model gateway with agent "bff". The gateway is the only model endpoint the BFF knows;
/// it never talks to Ollama or any external service.
/// </summary>
public sealed class GatewayEmbeddingClient(HttpClient http) : IEmbeddingClient
{
    public const string AgentName = "bff";

    public async Task<EmbeddingBatch> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        if (texts.Count == 0)
        {
            return new EmbeddingBatch(string.Empty, 0, []);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync("/v1/embed", new { agent = AgentName, texts }, KentOpsJson.Http, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ApiException(StatusCodes.Status503ServiceUnavailable, "Model gateway unavailable", ex.Message);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new ApiException(
                    StatusCodes.Status502BadGateway,
                    "Model gateway error",
                    $"POST /v1/embed returned {(int)response.StatusCode}.");
            }

            var body = await response.Content.ReadFromJsonAsync<GatewayEmbedResponse>(KentOpsJson.Http, cancellationToken)
                ?? throw new ApiException(StatusCodes.Status502BadGateway, "Model gateway error", "Empty embed response.");

            if (body.Vectors is null || body.Vectors.Length != texts.Count)
            {
                throw new ApiException(StatusCodes.Status502BadGateway, "Model gateway error", "Embed response has the wrong number of vectors.");
            }

            return new EmbeddingBatch(body.Model ?? string.Empty, body.Dim, body.Vectors);
        }
    }

    /// <summary>The fields of the EmbedResponse schema the BFF reads (contracts/model-gateway.openapi.yaml).</summary>
    private sealed record GatewayEmbedResponse(string? Model, int Dim, float[][]? Vectors);
}
