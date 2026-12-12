using System.Net.Http.Json;
using System.Text.Json;
using Kentops.ModelGateway.Configuration;
using Microsoft.Extensions.Options;

namespace Kentops.ModelGateway.Ollama;

/// <summary>
/// The only code that talks to Ollama. Per-call timeout; one retry on connection failure or 5xx;
/// no retry on 4xx or on timeout.
/// </summary>
public sealed class OllamaClient(HttpClient http, IOptions<OllamaOptions> options, ILogger<OllamaClient> logger)
{
    private const int MaxAttempts = 2;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly OllamaOptions _options = options.Value;

    public Task<OllamaChatResponse> ChatAsync(OllamaChatRequest body, CancellationToken ct) =>
        PostWithRetryAsync<OllamaChatResponse>("/api/chat", body, ct);

    public Task<OllamaEmbedResponse> EmbedAsync(OllamaEmbedRequest body, CancellationToken ct) =>
        PostWithRetryAsync<OllamaEmbedResponse>("/api/embed", body, ct);

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_options.RequestTimeoutSeconds));
        try
        {
            var tags = await http.GetFromJsonAsync<OllamaTagsResponse>("/api/tags", JsonOpts, cts.Token)
                ?? throw new OllamaUnavailableException("Ollama returned an empty tag list.");
            return (tags.Models ?? []).Select(m => m.Name ?? "").Where(n => n.Length > 0).ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OllamaTimeoutException();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            throw new OllamaUnavailableException("Ollama tag listing failed.", ex);
        }
    }

    /// <summary>Readiness probe: true when Ollama answers GET /api/tags.</summary>
    public async Task<bool> PingAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PingTimeout);
        try
        {
            using var resp = await http.GetAsync("/api/tags", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    private async Task<T> PostWithRetryAsync<T>(string path, object body, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await PostOnceAsync<T>(path, body, ct);
            }
            catch (OllamaTransientException ex) when (attempt < MaxAttempts)
            {
                logger.LogWarning("Ollama call {Path} failed on attempt {Attempt}, retrying: {Reason}", path, attempt, ex.Message);
                await Task.Delay(RetryDelay, ct);
            }
            catch (OllamaTransientException ex)
            {
                throw new OllamaUnavailableException($"Ollama call {path} failed after {attempt} attempts.", ex);
            }
        }
    }

    private async Task<T> PostOnceAsync<T>(string path, object body, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_options.RequestTimeoutSeconds));
        try
        {
            using var resp = await http.PostAsJsonAsync(path, body, JsonOpts, cts.Token);
            var status = (int)resp.StatusCode;
            if (status >= 500)
            {
                throw new OllamaTransientException($"Ollama answered HTTP {status}.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                throw new OllamaUnavailableException($"Ollama answered HTTP {status}.");
            }
            var parsed = await resp.Content.ReadFromJsonAsync<T>(JsonOpts, cts.Token);
            return parsed ?? throw new OllamaUnavailableException("Ollama returned an empty body.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Our per-call timeout (or HttpClient's own), not a caller cancellation.
            throw new OllamaTimeoutException();
        }
        catch (HttpRequestException ex)
        {
            throw new OllamaTransientException(ex.Message, ex);
        }
        catch (JsonException ex)
        {
            throw new OllamaUnavailableException("Ollama returned malformed JSON.", ex);
        }
    }
}
