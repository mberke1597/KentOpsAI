using System.Diagnostics;
using System.Text.Json;
using Kentops.ModelGateway.Api;
using Kentops.ModelGateway.Configuration;
using Kentops.ModelGateway.Ollama;
using Kentops.ModelGateway.Observability;
using Kentops.ModelGateway.Pii;
using Microsoft.Extensions.Options;

namespace Kentops.ModelGateway.Gateway;

/// <summary>Thrown when no concurrency slot frees up within the queue wait (maps to HTTP 429).</summary>
public sealed class GatewayBusyException() : Exception("Concurrency limit reached; try again later.");

/// <summary>Semaphore limiting concurrent Ollama calls, with a bounded queue wait.</summary>
public sealed class ConcurrencyGate : IDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _queueWait;

    public ConcurrencyGate(IOptions<GatewayOptions> options)
    {
        var o = options.Value;
        _slots = new SemaphoreSlim(o.MaxConcurrency, o.MaxConcurrency);
        _queueWait = TimeSpan.FromSeconds(o.QueueWaitSeconds);
    }

    public async Task<Lease> AcquireAsync(CancellationToken ct)
    {
        if (!await _slots.WaitAsync(_queueWait, ct))
        {
            throw new GatewayBusyException();
        }
        return new Lease(_slots);
    }

    public void Dispose() => _slots.Dispose();

    public readonly struct Lease(SemaphoreSlim slots) : IDisposable
    {
        public void Dispose() => slots.Release();
    }
}

/// <summary>Business logic of /v1/chat and /v1/embed: token cap, PII second pass, Ollama call, metrics, logs.</summary>
public sealed class GatewayService(
    OllamaClient ollama,
    PiiMasker masker,
    ConcurrencyGate gate,
    IOptions<GatewayOptions> gatewayOptions,
    IOptions<OllamaOptions> ollamaOptions,
    ILogger<GatewayService> logger)
{
    private const double DefaultTemperature = 0.2;

    private readonly GatewayOptions _gw = gatewayOptions.Value;
    private readonly OllamaOptions _ollama = ollamaOptions.Value;

    public async Task<ChatResponse> ChatAsync(ChatRequest req, CancellationToken ct)
    {
        var agent = req.Agent!;
        var task = req.Task!;
        var model = _ollama.ChatModel;

        // Second PII pass over every message content, before anything leaves the gateway.
        var counts = new Dictionary<string, int>();
        var messages = req.Messages!
            .Select(m => new OllamaMessage { Role = m.Role, Content = masker.Mask(m.Content!, counts) })
            .ToList();
        var maskedCount = 0;
        foreach (var (kind, n) in counts)
        {
            LlmMetrics.RecordPiiMasked(kind, n);
            maskedCount += n;
        }

        // Every call carries num_predict: default when omitted, clamped to the configured maximum.
        var maxTokens = Math.Min(req.MaxTokens ?? _gw.DefaultMaxTokens, _gw.MaxTokens);

        // A JSON Schema takes precedence over format "json"; both are passed through unchanged.
        object? format = req.JsonSchema is { } schema ? schema : req.Format;

        var body = new OllamaChatRequest
        {
            Model = model,
            Messages = messages,
            Format = format,
            Options = new OllamaModelOptions
            {
                NumPredict = maxTokens,
                Temperature = req.Temperature ?? DefaultTemperature,
            },
        };

        var outcome = LlmMetrics.OutcomeError;
        try
        {
            using var _ = await gate.AcquireAsync(ct);
            var sw = Stopwatch.StartNew();
            var r = await ollama.ChatAsync(body, ct);
            sw.Stop();

            var text = r.Message?.Content
                ?? throw new OllamaUnavailableException("Ollama response had no message content.");
            var promptTokens = r.PromptEvalCount ?? 0;
            var completionTokens = r.EvalCount ?? 0;
            var gpuNs = (r.EvalDuration ?? 0) + (r.PromptEvalDuration ?? 0);
            var responseModel = r.Model ?? model;

            outcome = LlmMetrics.OutcomeOk;
            LlmMetrics.RecordRequest(agent, responseModel, task, outcome);
            LlmMetrics.RecordTokens(agent, responseModel, promptTokens, completionTokens);
            LlmMetrics.RecordLatency(agent, responseModel, sw.Elapsed);
            LlmMetrics.RecordGpuSeconds(agent, responseModel, gpuNs / 1e9);

            logger.LogInformation(
                "llm chat agent={Agent} task={Task} model={Model} outcome={Outcome} promptTokens={PromptTokens} completionTokens={CompletionTokens} latencyMs={LatencyMs} maskedCount={MaskedCount}",
                agent, task, responseModel, outcome, promptTokens, completionTokens, sw.ElapsedMilliseconds, maskedCount);

            return new ChatResponse
            {
                Text = text,
                Model = responseModel,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                LatencyMs = sw.ElapsedMilliseconds,
                GpuMs = gpuNs / 1_000_000,
                Masked = new MaskedInfo { Count = maskedCount, Kinds = counts.Keys.Order().ToArray() },
            };
        }
        catch (GatewayBusyException)
        {
            LlmMetrics.RecordRequest(agent, model, task, LlmMetrics.OutcomeRejected);
            logger.LogWarning("llm chat rejected agent={Agent} task={Task} model={Model} outcome=rejected", agent, task, model);
            throw;
        }
        catch (OllamaTimeoutException)
        {
            LlmMetrics.RecordRequest(agent, model, task, LlmMetrics.OutcomeTimeout);
            logger.LogWarning("llm chat timed out agent={Agent} task={Task} model={Model} outcome=timeout", agent, task, model);
            throw;
        }
        catch (OllamaUnavailableException)
        {
            LlmMetrics.RecordRequest(agent, model, task, LlmMetrics.OutcomeError);
            logger.LogWarning("llm chat failed agent={Agent} task={Task} model={Model} outcome=error", agent, task, model);
            throw;
        }
    }

    public async Task<EmbedResponse> EmbedAsync(EmbedRequest req, CancellationToken ct)
    {
        var texts = req.Texts!;
        using var _ = await gate.AcquireAsync(ct);
        var r = await ollama.EmbedAsync(new OllamaEmbedRequest { Model = _ollama.EmbedModel, Input = texts }, ct);

        var vectors = r.Embeddings?.Select(v => v.ToArray()).ToArray()
            ?? throw new OllamaUnavailableException("Ollama embed response had no embeddings.");
        if (vectors.Length != texts.Count || vectors[0].Length == 0)
        {
            throw new OllamaUnavailableException("Ollama embed response does not match the request.");
        }

        logger.LogInformation("embed agent={Agent} model={Model} count={Count} dim={Dim}",
            req.Agent, _ollama.EmbedModel, vectors.Length, vectors[0].Length);

        return new EmbedResponse
        {
            Model = r.Model ?? _ollama.EmbedModel,
            // Dimension is read from the model output, never hard-coded.
            Dim = vectors[0].Length,
            Vectors = vectors,
        };
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct) =>
        await ollama.ListModelsAsync(ct);
}
