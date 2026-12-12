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
