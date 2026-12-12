using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Services.Ops;

/// <summary>
/// Folds open incidents and metric signals into a service status (ok | warn | bad), contract ServiceStatus.
/// <list type="bullet">
/// <item>bad: an open critical incident, or the service is down (monitored services only), or error rate at least 10 %</item>
/// <item>warn: an open warning incident, or partial up state, or error rate at least 1 %, or p95 at least 1000 ms</item>
/// <item>ok: otherwise. Open incidents of severity info do not change the status.</item>
/// </list>
/// Pass null for <paramref name="upState"/> when the service is not monitored (no samples, placeholder, or unknown): its
/// missing metrics then do not count as a failure.
/// </summary>
public static class ServiceHealth
{
    public const double WarnErrorPercent = 1;
    public const double BadErrorPercent = 10;
    public const double WarnLatencyMs = 1000;

    public const string Ok = "ok";
    public const string Warn = "warn";
    public const string Bad = "bad";

    public static string Fold(
        IEnumerable<Severity> openIncidentSeverities,
        string? upState,
        double? errorRatePercent,
        double? latencyP95Ms)
    {
        var severities = openIncidentSeverities.ToList();
        if (severities.Contains(Severity.Critical)
            || upState == UpStates.Down
            || errorRatePercent >= BadErrorPercent)
        {
            return Bad;
        }

        if (severities.Contains(Severity.Warning)
            || upState == UpStates.Partial
            || errorRatePercent >= WarnErrorPercent
            || latencyP95Ms >= WarnLatencyMs)
        {
            return Warn;
        }

        return Ok;
    }

    /// <summary>Worst status of a set (bad over warn over ok). Empty set is ok.</summary>
    public static string Worst(IEnumerable<string> statuses)
    {
        var list = statuses.ToList();
        if (list.Contains(Bad))
        {
            return Bad;
        }
        return list.Contains(Warn) ? Warn : Ok;
    }
}

/// <summary>Up states of contract UpState (up | partial | down | unknown).</summary>
public static class UpStates
{
    public const string Up = "up";
    public const string Partial = "partial";
    public const string Down = "down";

    /// <summary>No telemetry to judge by: the metric source is unreachable, or the service never reported (placeholder, no generator).</summary>
    public const string Unknown = "unknown";
}
