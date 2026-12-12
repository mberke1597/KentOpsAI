using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Services.Ops;

/// <summary>KPI values of one time window. Null means "no data in the window" (never zero by default).</summary>
public sealed record KpiValues(
    int AlertCount,
    int IncidentCount,
    int ResolvedCount,
    int ClosedByAi,
    int ClosedByTeam,
    double? AlertToIncidentRatio,
    double? MttrMinutes,
    double? TimeToDetectMinutes,
    double? AiResponseSeconds,
    double? ReviewMinutes,
    double? TimeToPrMinutes,
    double? ClosedByAiRatio);

/// <summary>
/// Pure KPI arithmetic over domain rows (no I/O, no clock). Windows are half-open: [from, to).
/// <list type="bullet">
/// <item>alert-to-incident ratio: alerts starting in the window / incidents created in the window</item>
/// <item>MTTR (time to resolve): resolvedAt - createdAt, over incidents resolved in the window</item>
/// <item>time to detect: createdAt - earliest linked alert startsAt, over incidents created in the window</item>
/// <item>AI response: first analysis createdAt - createdAt (incidents created in the window)</item>
/// <item>review time: first_operator_action_at - createdAt (incidents created in the window)</item>
/// <item>time to PR: first fix PR createdAt - createdAt (incidents created in the window)</item>
/// <item>closed by AI: resolved incident whose fix PR was merged at or before resolvedAt. The merge time is
/// fix_prs.merged_at (rows from before that column existed fall back to updated_at).</item>
/// <item>closed by team: resolved incident that was not closed by AI</item>
/// </list>
/// </summary>
public static class KpiMath
{
    public static KpiValues Compute(
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyList<Incident> incidents,
        IReadOnlyList<FixPr> fixPrs,
        IReadOnlyList<Alert> alerts)
    {
        var created = incidents.Where(i => InWindow(i.CreatedAt, from, to)).ToList();
        var resolved = incidents.Where(i => i.ResolvedAt is { } r && InWindow(r, from, to)).ToList();
        var alertCount = alerts.Count(a => InWindow(a.StartsAt, from, to));

        var fixPrsByIncident = fixPrs.GroupBy(f => f.IncidentId).ToDictionary(g => g.Key, g => g.ToList());
        var closedByAi = resolved.Count(i => ClosedByAi(i, fixPrsByIncident));
        var closedByTeam = resolved.Count - closedByAi;

        return new KpiValues(
            AlertCount: alertCount,
            IncidentCount: created.Count,
            ResolvedCount: resolved.Count,
            ClosedByAi: closedByAi,
            ClosedByTeam: closedByTeam,
            AlertToIncidentRatio: created.Count == 0 ? null : (double)alertCount / created.Count,
            MttrMinutes: Average(resolved.Select(i => (i.ResolvedAt!.Value - i.CreatedAt).TotalMinutes)),
            TimeToDetectMinutes: Average(created.Select(DetectionMinutes).OfType<double>()),
            AiResponseSeconds: Average(created.Select(i => AiResponseSeconds(i)).OfType<double>()),
            ReviewMinutes: Average(created
                .Where(i => i.FirstOperatorActionAt is not null)
                .Select(i => (i.FirstOperatorActionAt!.Value - i.CreatedAt).TotalMinutes)),
            TimeToPrMinutes: Average(created.Select(i => TimeToPrMinutes(i, fixPrsByIncident)).OfType<double>()),
            ClosedByAiRatio: resolved.Count == 0 ? null : (double)closedByAi / resolved.Count);
    }

    /// <summary>True when the incident was resolved after one of its fix PRs was merged.</summary>
    public static bool ClosedByAi(Incident incident, IReadOnlyDictionary<Guid, List<FixPr>> fixPrsByIncident)
    {
        if (incident.ResolvedAt is not { } resolvedAt || !fixPrsByIncident.TryGetValue(incident.Id, out var prs))
        {
            return false;
        }

        return prs.Any(p => p.Status == FixPrStatus.Merged && (p.MergedAt ?? p.UpdatedAt) <= resolvedAt);
    }

    private static double? DetectionMinutes(Incident incident)
    {
        var alertStarts = incident.Links.Where(l => l.Alert is not null).Select(l => l.Alert!.StartsAt).ToList();
        if (alertStarts.Count == 0)
        {
            return null;
        }

        return Math.Max(0, (incident.CreatedAt - alertStarts.Min()).TotalMinutes);
    }

    private static double? AiResponseSeconds(Incident incident)
    {
        if (incident.Analyses.Count == 0)
        {
            return null;
        }

        return (incident.Analyses.Min(a => a.CreatedAt) - incident.CreatedAt).TotalSeconds;
    }

    private static double? TimeToPrMinutes(Incident incident, IReadOnlyDictionary<Guid, List<FixPr>> fixPrsByIncident)
    {
        if (!fixPrsByIncident.TryGetValue(incident.Id, out var prs) || prs.Count == 0)
        {
            return null;
        }

        return (prs.Min(p => p.CreatedAt) - incident.CreatedAt).TotalMinutes;
    }

    private static bool InWindow(DateTimeOffset value, DateTimeOffset from, DateTimeOffset to) => value >= from && value < to;

    private static double? Average(IEnumerable<double> values)
    {
        var list = values.ToList();
        return list.Count == 0 ? null : list.Average();
    }
}
