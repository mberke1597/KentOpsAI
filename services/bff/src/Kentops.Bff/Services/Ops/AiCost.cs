namespace Kentops.Bff.Services.Ops;

/// <summary>
/// Notional ("tahmini") AI cost and budget arithmetic. Estimate = GPU seconds x AiUsage:TryPerGpuSecond, in TRY.
/// Nothing is billed; the number only makes local GPU time comparable with a budget.
/// </summary>
public static class AiCost
{
    public const string Currency = "TRY";
    public const string Method = "tahmini: GPU saniye x AiUsage:TryPerGpuSecond (faturalanmaz)";

    /// <summary>Length of a stats range in days. Null for an unknown range.</summary>
    public static int? WindowDays(string? range) => range switch
    {
        "24h" => 1,
        "7d" => 7,
        "30d" => 30,
        _ => null,
    };

    public static string WindowLength(int days) => days == 1 ? "24h" : $"{days}d";

    public static double Estimate(double gpuSeconds, double tryPerGpuSecond) =>
        Math.Round(Math.Max(0, gpuSeconds) * tryPerGpuSecond, 2, MidpointRounding.AwayFromZero);

    /// <summary>The range gets the prorated share of the monthly GPU-second budget (30-day month).</summary>
    public static double BudgetLimit(double budgetPerMonth, int windowDays) => budgetPerMonth * windowDays / 30.0;

    public static double UsedPercent(double gpuSeconds, double limit) => limit <= 0 ? 0 : gpuSeconds / limit * 100;

    /// <summary>Estimate per incident opened in the range. Null when the range has no incidents.</summary>
    public static double? PerIncident(double estimate, int incidents) =>
        incidents <= 0 ? null : Math.Round(estimate / incidents, 2, MidpointRounding.AwayFromZero);
}
