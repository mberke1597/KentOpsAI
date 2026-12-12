namespace Kentops.Bff.Services.Ops;

/// <summary>
/// AI usage settings (`AiUsage` section, env AiUsage__*). The cost is NOTIONAL: GPU seconds x a configured TRY rate.
/// No money is billed and no external pricing is used; local inference has no real cost.
/// </summary>
public sealed class AiUsageOptions
{
    public const string SectionName = "AiUsage";

    /// <summary>Notional TRY per GPU second (tahmini maliyet).</summary>
    public double TryPerGpuSecond { get; set; } = 0.0065;

    /// <summary>Configured GPU-second budget per 30 days. A range gets the prorated share of it.</summary>
    public double BudgetGpuSecondsPerMonth { get; set; } = 108000;

    public string ModelName { get; set; } = "qwen2.5:7b";
    public string ModelProfile { get; set; } = "q4_K_M, 8 GB VRAM, RTX 4070";
    public string EmbeddingModel { get; set; } = "bge-m3";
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
