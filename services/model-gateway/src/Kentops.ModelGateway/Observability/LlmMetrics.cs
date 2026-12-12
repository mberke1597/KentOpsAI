using Prometheus;

namespace Kentops.ModelGateway.Observability;

/// <summary>Prometheus metrics of section 5.4 of plan.md. Names and labels are part of the contract.</summary>
public static class LlmMetrics
{
    public const string OutcomeOk = "ok";
    public const string OutcomeError = "error";
    public const string OutcomeTimeout = "timeout";
    public const string OutcomeRejected = "rejected";

    private static readonly Counter Requests = Metrics.CreateCounter(
        "kentops_llm_requests_total", "LLM requests by caller, model, task and outcome.",
        new CounterConfiguration { LabelNames = ["agent", "model", "task", "outcome"] });

    private static readonly Counter Tokens = Metrics.CreateCounter(
        "kentops_llm_tokens_total", "LLM tokens by caller, model and direction.",
        new CounterConfiguration { LabelNames = ["agent", "model", "direction"] });

    private static readonly Histogram Latency = Metrics.CreateHistogram(
        "kentops_llm_latency_seconds", "Ollama call latency in seconds.",
        new HistogramConfiguration { LabelNames = ["agent", "model"] });

    private static readonly Counter GpuSeconds = Metrics.CreateCounter(
        "kentops_llm_gpu_seconds_total", "Ollama eval_duration + prompt_eval_duration in seconds.",
        new CounterConfiguration { LabelNames = ["agent", "model"] });

    private static readonly Counter PiiMasked = Metrics.CreateCounter(
        "kentops_llm_pii_masked_total", "Values masked by the gateway's second PII pass, by kind.",
        new CounterConfiguration { LabelNames = ["kind"] });

    // Always 0: the gateway never calls an external LLM. Exported at startup as evidence.
    private static readonly Counter ExternalCalls = Metrics.CreateCounter(
        "kentops_llm_external_calls_total", "Calls to external LLM APIs (always 0).");

    /// <summary>Exports the always-zero series immediately, so it is visible from the first scrape.</summary>
    public static void Initialize() => ExternalCalls.Inc(0);

    public static void RecordRequest(string agent, string model, string task, string outcome) =>
        Requests.WithLabels(agent, model, task, outcome).Inc();

    public static void RecordTokens(string agent, string model, int prompt, int completion)
    {
        Tokens.WithLabels(agent, model, "prompt").Inc(prompt);
        Tokens.WithLabels(agent, model, "completion").Inc(completion);
    }

    public static void RecordLatency(string agent, string model, TimeSpan elapsed) =>
        Latency.WithLabels(agent, model).Observe(elapsed.TotalSeconds);

    public static void RecordGpuSeconds(string agent, string model, double seconds) =>
        GpuSeconds.WithLabels(agent, model).Inc(seconds);

    public static void RecordPiiMasked(string kind, int count) =>
        PiiMasked.WithLabels(kind).Inc(count);
}
