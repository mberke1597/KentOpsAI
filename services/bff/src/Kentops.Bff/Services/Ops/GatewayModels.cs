using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;

namespace Kentops.Bff.Services.Ops;

/// <summary>Models the model gateway serves (GET /v1/models, contracts/model-gateway.openapi.yaml). Null = gateway unreachable.</summary>
public interface IGatewayModels
{
    Task<IReadOnlyList<string>?> ListAsync(CancellationToken cancellationToken);
}

/// <summary>Reads GET /v1/models from the gateway and caches the answer for a minute (a failure is cached for 10 seconds).</summary>
public sealed class GatewayModelsClient(HttpClient http, IMemoryCache cache) : IGatewayModels
{
    private const string CacheKey = "gateway:models";

    public async Task<IReadOnlyList<string>?> ListAsync(CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(CacheKey, out IReadOnlyList<string>? cached))
        {
            return cached;
        }

        IReadOnlyList<string>? models = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var body = await http.GetFromJsonAsync<ModelListBody>("/v1/models", timeout.Token);
            models = body?.Models ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }

        cache.Set(CacheKey, models, models is null ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(1));
        return models;
    }

    private sealed record ModelListBody([property: JsonPropertyName("models")] List<string>? Models);
}

/// <summary>
/// Picks the chat and embedding model names shown on the dashboard. The configured names (ConfigMap model-gateway-config of
/// the active profile, passed to the BFF as AiUsage__ModelName / AiUsage__EmbeddingModel) say which is which; the gateway list
/// says what is really served and wins on spelling (for example `nomic-embed-text:latest`). Nothing is hard-coded: with no
/// config and no gateway the names are empty and the UI shows "no data".
/// </summary>
public static class AiModelResolver
{
    private static readonly string[] EmbeddingHints = ["embed", "bge", "e5", "minilm", "gte"];

    public static (string Chat, string Embedding) Resolve(AiUsageOptions options, IReadOnlyList<string>? served)
    {
        var names = served ?? [];
        var embedding = names.FirstOrDefault(n => Same(options.EmbeddingModel, n))
            ?? names.FirstOrDefault(IsEmbedding)
            ?? options.EmbeddingModel;
        var chat = names.FirstOrDefault(n => Same(options.ModelName, n))
            ?? names.FirstOrDefault(n => !IsEmbedding(n) && !Same(embedding, n))
            ?? options.ModelName;
        return (Clean(chat), Clean(embedding));
    }

    private static bool Same(string configured, string served) =>
        !string.IsNullOrWhiteSpace(configured) && string.Equals(Clean(configured), Clean(served), StringComparison.OrdinalIgnoreCase);

    private static bool IsEmbedding(string name) =>
        EmbeddingHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase));

    private static string Clean(string name) =>
        name.EndsWith(":latest", StringComparison.OrdinalIgnoreCase) ? name[..^":latest".Length] : name;
}
