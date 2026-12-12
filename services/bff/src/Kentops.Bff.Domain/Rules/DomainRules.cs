using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Domain.Rules;

public static class SeverityRules
{
    /// <summary>Highest severity of the given values, or <paramref name="fallback"/> when there are none.</summary>
    public static Severity MaxOr(IEnumerable<Severity> values, Severity fallback)
    {
        ArgumentNullException.ThrowIfNull(values);
        var any = false;
        var max = Severity.Info;
        foreach (var value in values)
        {
            if (!any || value > max)
            {
                max = value;
            }
            any = true;
        }
        return any ? max : fallback;
    }
}

/// <summary>
/// Incident status transitions (PATCH /internal/incidents/{id}). The lifecycle moves forward only:
/// open -> analyzing -> mitigating -> resolved, and open may jump straight to mitigating or resolved. A status never goes
/// back, and resolved is terminal. Setting the current status again is allowed and changes nothing.
/// </summary>
public static class IncidentStatusRules
{
    /// <summary>True when an incident may move from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static bool CanTransition(IncidentStatus from, IncidentStatus to)
    {
        if (from == to)
        {
            return true;
        }
        return from != IncidentStatus.Resolved && Rank(to) > Rank(from);
    }

    private static int Rank(IncidentStatus status) => status switch
    {
        IncidentStatus.Open => 0,
        IncidentStatus.Analyzing => 1,
        IncidentStatus.Mitigating => 2,
        IncidentStatus.Resolved => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };
}

public static class AnalysisRules
{
    /// <summary>Confidence must be a finite number in the closed range 0..1.</summary>
    public static bool IsValidConfidence(double confidence) =>
        !double.IsNaN(confidence) && !double.IsInfinity(confidence) && confidence >= 0.0 && confidence <= 1.0;
}

public static class AlertRules
{
    /// <summary>Labels every alert must carry (internal-api.openapi.yaml, AlertmanagerWebhook).</summary>
    public static readonly string[] RequiredLabels = ["alertname", "service", "team", "severity"];

    /// <summary>
    /// Postgres stores timestamptz with microsecond precision. Truncating the incoming timestamp keeps the
    /// (fingerprint, startsAt) dedupe lookup exact.
    /// </summary>
    public static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks;
        return new DateTimeOffset(ticks - (ticks % 10), TimeSpan.Zero);
    }
}
