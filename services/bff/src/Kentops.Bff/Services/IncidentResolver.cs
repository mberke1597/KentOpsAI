using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>
/// Moves an incident to resolved once the problem is really gone. Called after every Alertmanager "resolved" and after every
/// Argo CD sync, so the order of the two does not matter. The incident resolves when ALL of these hold:
/// <list type="bullet">
/// <item>it has linked alerts and every one of them is resolved;</item>
/// <item>no fix PR of it is still open (waiting for a human); closed PRs are ignored;</item>
/// <item>if a fix PR was merged, Argo CD has synced the service at or after the merge (the fix is actually deployed).</item>
/// </list>
/// "Closed by AI" (KpiMath.ClosedByAi) follows from this: the merge precedes the sync, which precedes resolvedAt.
/// Sets resolved_at (MTTR = resolved_at - created_at) and publishes incident.resolved through the outbox (the hub turns it into
/// incidentResolved and resourceChanged). The caller saves.
/// </summary>
public sealed class IncidentResolver(KentOpsDbContext db)
{
    /// <param name="syncJustRecorded">The caller added an Argo CD deployment in the same unit of work (not saved yet).</param>
    public async Task<bool> TryResolveAsync(Incident incident, DateTimeOffset now, bool syncJustRecorded, CancellationToken cancellationToken)
    {
        if (incident.Status == IncidentStatus.Resolved
            || !IncidentStatusRules.CanTransition(incident.Status, IncidentStatus.Resolved))
        {
            return false;
        }

        var alertStatuses = await (from l in db.IncidentAlerts
                                   join a in db.Alerts on l.AlertId equals a.Id
                                   where l.IncidentId == incident.Id
                                   select a.Status)
            .ToListAsync(cancellationToken);
        if (alertStatuses.Count == 0 || alertStatuses.Any(s => s != AlertStatus.Resolved))
        {
            return false;
        }

        var fixPrs = await db.FixPrs.AsNoTracking().Where(f => f.IncidentId == incident.Id).ToListAsync(cancellationToken);
        if (fixPrs.Any(f => f.Status == FixPrStatus.Open))
        {
            return false;
        }

        var merged = fixPrs.Where(f => f.Status == FixPrStatus.Merged).ToList();
        if (merged.Count > 0 && !syncJustRecorded && !await SyncedAfterMergeAsync(incident, merged, cancellationToken))
        {
            return false;
        }

        incident.Status = IncidentStatus.Resolved;
        incident.ResolvedAt = now;
        incident.Touch(now);
        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            StreamSchemas.IncidentResolved,
            IncidentEventV1.From(incident),
            now));
        return true;
    }

    private async Task<bool> SyncedAfterMergeAsync(Incident incident, List<FixPr> merged, CancellationToken cancellationToken)
    {
        var mergeTime = merged.Max(f => f.MergedAt ?? f.UpdatedAt);
        var services = merged.Select(f => f.Service).OfType<string>().Concat(incident.Services).Distinct().ToList();
        var syncs = await db.Deployments.AsNoTracking()
            .Where(d => d.Source == DeploymentSource.Argocd && d.DeployedAt >= mergeTime)
            .Select(d => d.Service)
            .ToListAsync(cancellationToken);
        return syncs.Any(services.Contains);
    }
}
