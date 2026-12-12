namespace Kentops.Bff.Services.Ops;

/// <summary>
/// AI usage settings (`AiUsage` section, env AiUsage__*). The cost is NOTIONAL: GPU seconds x a configured TRY rate.
/// No money is billed and no external pricing is used; local inference has no real cost.
/// The model fields (ModelName, ModelProfile, EmbeddingModel) are filled from the active profile's ConfigMap by the Deployment.
/// </summary>
public sealed class AiUsageOptions
{
    public const string SectionName = "AiUsage";

    /// <summary>Notional TRY per GPU second (tahmini maliyet).</summary>
    public double TryPerGpuSecond { get; set; } = 0.0065;

    /// <summary>Configured GPU-second budget per 30 days. A range gets the prorated share of it.</summary>
    public double BudgetGpuSecondsPerMonth { get; set; } = 108000;

    // No defaults on purpose: the active profile decides (infra/platform/model-gateway/overlays/<dev|demo>, ConfigMap
    // model-gateway-config: CHAT_MODEL, EMBED_MODEL, MODEL_PROFILE), and the gateway's /v1/models says what is served.
    public string ModelName { get; set; } = string.Empty;
    public string ModelProfile { get; set; } = string.Empty;
    public string EmbeddingModel { get; set; } = string.Empty;
}

/// <summary>One AI agent known to the platform (contracts/bff-api.openapi.yaml, AgentStatus).</summary>
public sealed record AgentCatalogEntry(string Id, string DisplayName, string Kind);

/// <summary>
/// Agents shown on GET /bff/agents. The `Id` matches the `agent` label of the model gateway metrics and the `agent`
/// column of agent_runs.
/// </summary>
public static class AgentCatalog
{
    public static IReadOnlyList<AgentCatalogEntry> All { get; } =
    [
        new("orchestrator", "Orkestratör ajanı", "orchestrator"),
        new("monitoring", "İzleme ajanı", "monitoring"),
        new("suggestion", "Öneri ajanı", "suggestion"),
        new("postmortem", "Postmortem ajanı", "postmortem"),
        new("stub-agent", "Stub ajan", "stub"),
    ];
}
