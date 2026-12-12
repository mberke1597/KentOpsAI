namespace Kentops.Bff.Services.Prometheus;

/// <summary>
/// PromQL of the executive dashboard, built from the v1 metric names in contracts/otel-conventions.md (section "What the
/// dashboard derives from metrics") and the AI platform metrics of the model gateway (section "AI platform metrics").
/// Every service-level query is grouped by `service_name`. Error ratios add `or ... * 0` so that a service without any 5xx
/// still yields a zero series instead of an empty result.
/// </summary>
public static class PromQueries
{
    private const string Requests = "http_server_request_duration_seconds_count";
    private const string Requests5xx = "http_server_request_duration_seconds_count{http_response_status_code=~\"5..\"}";
    private const string Buckets = "http_server_request_duration_seconds_bucket";

    /// <summary>
    /// `process.cpu.utilization` (contracts/otel-conventions.md, required for every service). It is the liveness signal of
    /// services that do not serve HTTP (databases, workers) and of any service that has not served a request yet.
    /// </summary>
    private const string Cpu = "process_cpu_utilization_ratio";

    /// <summary>Unix seconds of the newest sample per instance (request or CPU series), looking back at most 5 minutes.</summary>
    private const string LastSeenPerInstance =
        $"max by (service_name, service_instance_id) (timestamp({Requests}) or timestamp({Cpu}))";

    /// <summary>Error ratio as a fraction (0..1) per service, over 5 minutes.</summary>
    public static string ErrorRatio =>
        $"(sum by (service_name) (rate({Requests5xx}[5m])) or sum by (service_name) (rate({Requests}[5m])) * 0)"
        + $" / sum by (service_name) (rate({Requests}[5m]))";

    /// <summary>Error rate in percent per service (instant, and range for the hourly series).</summary>
    public static string ErrorRatePercent => $"100 * ({ErrorRatio})";

    /// <summary>p95 latency in milliseconds per service (the histogram is in seconds).</summary>
    public static string LatencyP95Ms =>
        $"1000 * histogram_quantile(0.95, sum by (le, service_name) (rate({Buckets}[5m])))";

    /// <summary>Daily availability in percent: share of 1-minute samples where the 5xx ratio stays below 5 %. Use with a daily range step.</summary>
    public static string AvailabilityPercentDaily => $"100 * avg_over_time((({ErrorRatio}) < bool 0.05)[1d:1m])";

    /// <summary>Unix seconds of the last sample per service (the "last seen" signal).</summary>
    public static string LastSeen => $"max by (service_name) ({LastSeenPerInstance})";

    /// <summary>Instances seen in the last 5 minutes per service.</summary>
    public static string InstancesTotal => $"count by (service_name) ({LastSeenPerInstance})";

    /// <summary>Instances that reported in the last 120 seconds (loggen pushes every 15 s) per service.</summary>
    public static string InstancesUp => $"count by (service_name) ((time() - ({LastSeenPerInstance})) < 120)";

    /// <summary>
    /// Services that reported anything in the last day. A service that is in the topology but absent here has no telemetry at
    /// all (up state unknown); one that is present here but silent now is down.
    /// </summary>
    public static string SeenLastDay =>
        $"count by (service_name) (last_over_time({Requests}[1d]) or last_over_time({Cpu}[1d]))";

    /// <summary>Failed requests in the last hour per service. Used as the users-affected estimate.</summary>
    public static string Failed1h => $"sum by (service_name) (increase({Requests5xx}[1h]))";

    /// <summary>AI platform: requests per agent and model over the window (for example "24h", "7d", "30d").</summary>
    public static string LlmRequests(string window) => $"sum by (agent, model) (increase(kentops_llm_requests_total[{window}]))";

    /// <summary>AI platform: tokens per agent, model and direction over the window.</summary>
    public static string LlmTokens(string window) => $"sum by (agent, model, direction) (increase(kentops_llm_tokens_total[{window}]))";

    /// <summary>AI platform: GPU seconds per agent and model over the window.</summary>
    public static string LlmGpuSeconds(string window) => $"sum by (agent, model) (increase(kentops_llm_gpu_seconds_total[{window}]))";

    /// <summary>AI platform: values masked by the gateway's second PII pass over the window.</summary>
    public static string LlmPiiMasked(string window) => $"sum(increase(kentops_llm_pii_masked_total[{window}]))";

    /// <summary>AI platform: calls to external LLM APIs over the window. Always 0 by design.</summary>
    public static string LlmExternalCalls(string window) => $"sum(increase(kentops_llm_external_calls_total[{window}]))";

    /// <summary>AI platform: total tokens per step, for the hourly (24h) or daily (longer) series.</summary>
    public static string LlmTokensStep(string step) => $"sum(increase(kentops_llm_tokens_total[{step}]))";
}
