using System.Security.Cryptography;
using System.Text;
using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Webhooks;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>
/// Argo CD notifications (on-deployed, on-sync-succeeded) for the demo city apps (contracts/gitea-pr.md, step 3).
/// Every handled notification records a `deployments` row (source argocd, revision, image tag, previous image tag from the
/// latest deployment of the app). The row's idempotency key is derived from (app, revision, imageTag): Argo CD sends both
/// on-deployed and on-sync-succeeded for one sync, so the second one is a duplicate and publishes nothing.
/// When the sync is the first one after a merged fix PR (same service, PR merged at or before the sync, no earlier Argo CD
/// sync since the merge), sync.completed is published. If every alert linked to the incident is resolved at that point, the
/// incident resolves and incident.resolved is published. Otherwise the incident stays mitigating.
/// </summary>
public sealed class ArgoCdWebhookService(KentOpsDbContext db, TimeProvider clock)
{
    public const string OnDeployed = "on-deployed";
    public const string OnSyncSucceeded = "on-sync-succeeded";
    public const string OnHealthDegraded = "on-health-degraded";
    private const int MaxAppLength = 128;
    private const int MaxRevisionLength = 64;
    private const int MaxImageTagLength = 256;

    private static readonly string[] KnownEvents = [OnDeployed, OnSyncSucceeded, OnHealthDegraded];

    public async Task<WebhookResultDto> HandleAsync(ArgoCdNotification notification, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        var eventName = notification.Event?.Trim().ToLowerInvariant();
        if (eventName is null || !KnownEvents.Contains(eventName))
        {
            errors.Add("event", "event must be on-deployed, on-sync-succeeded or on-health-degraded.");
        }
        FieldChecks.Required(errors, "app", notification.App, MaxAppLength);
        FieldChecks.Required(errors, "revision", notification.Revision, MaxRevisionLength);
        FieldChecks.ThrowIfInvalid(errors);

        if (eventName == OnHealthDegraded)
        {
            return new WebhookResultDto("ignored", "not_handled");
        }

        var app = notification.App!.Trim();
        var revision = notification.Revision!.Trim();
        var imageTag = notification.ImageTag?.Trim();
        if (string.IsNullOrEmpty(imageTag))
        {
            // deployments.image_tag is required; without it the sync cannot be recorded.
            return new WebhookResultDto("ignored", "no_image_tag");
        }
        if (imageTag.Length > MaxImageTagLength)
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["imageTag"] = [$"imageTag must be at most {MaxImageTagLength} characters."],
            });
        }

        var now = clock.GetUtcNow();
        var deployedAt = notification.SyncedAt?.ToUniversalTime() ?? now;
        var key = DeploymentKey(app, revision, imageTag);
        if (await db.Deployments.AnyAsync(d => d.IdempotencyKey == key, cancellationToken))
        {
            return new WebhookResultDto("duplicate");
        }

        var previousImageTag = await db.Deployments.AsNoTracking()
            .Where(d => d.Service == app)
            .OrderByDescending(d => d.DeployedAt)
            .Select(d => d.ImageTag)
            .FirstOrDefaultAsync(cancellationToken);
        db.Deployments.Add(new Deployment
        {
            Id = Guid.NewGuid(),
            Service = app,
            ImageTag = imageTag,
            PreviousImageTag = previousImageTag,
            Revision = revision,
            DeployedAt = deployedAt,
            Source = DeploymentSource.Argocd,
            IdempotencyKey = key,
            CreatedAt = now,
        });

        var match = await FindMergedFixAsync(app, deployedAt, cancellationToken);
        if (match is null)
        {
            await SaveAsync(cancellationToken);
            return new WebhookResultDto("recorded");
        }

        var (fix, incident) = match.Value;
        var alreadySynced = await db.Deployments.AnyAsync(
            d => d.Service == app
                && d.Source == DeploymentSource.Argocd
                && d.DeployedAt >= fix.UpdatedAt
                && d.DeployedAt < deployedAt,
            cancellationToken);
        if (alreadySynced)
        {
            await SaveAsync(cancellationToken);
            return new WebhookResultDto("recorded", "sync_already_recorded");
        }

        incident.Touch(now);
        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            StreamSchemas.SyncCompleted,
            IncidentEventV1.From(incident) with { Sync = new SyncBlock(app, revision, notification.Health?.Trim()) },
            now));

        var resolved = await TryResolveAsync(incident, now, cancellationToken);
        await SaveAsync(cancellationToken);
        return new WebhookResultDto("synced", resolved ? "incident_resolved" : null);
    }

    /// <summary>
    /// The merged fix PR this sync completes: same service (the PR's service, or the incident's services when the PR has none),
    /// merged at or before the sync, incident not yet resolved. The most recently merged PR wins.
    /// </summary>
    private async Task<(FixPr Fix, Incident Incident)?> FindMergedFixAsync(
        string app,
        DateTimeOffset deployedAt,
        CancellationToken cancellationToken)
    {
        var candidates = await (from f in db.FixPrs
                                join i in db.Incidents on f.IncidentId equals i.Id
                                where f.Status == FixPrStatus.Merged
                                    && f.UpdatedAt <= deployedAt
                                    && i.Status != IncidentStatus.Resolved
                                select new { Fix = f, Incident = i })
            .ToListAsync(cancellationToken);

        var match = candidates
            .Where(c => c.Fix.Service is { } service ? service == app : c.Incident.Services.Contains(app))
            .OrderByDescending(c => c.Fix.UpdatedAt)
            .FirstOrDefault();
        return match is null ? null : (match.Fix, match.Incident);
    }

    /// <summary>Resolves the incident only when it has linked alerts and all of them are resolved; otherwise nothing changes.</summary>
    private async Task<bool> TryResolveAsync(Incident incident, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var alertStatuses = await (from l in db.IncidentAlerts
                                   join a in db.Alerts on l.AlertId equals a.Id
                                   where l.IncidentId == incident.Id
                                   select a.Status)
            .ToListAsync(cancellationToken);
        if (alertStatuses.Count == 0
            || alertStatuses.Any(s => s != AlertStatus.Resolved)
            || !IncidentStatusRules.CanTransition(incident.Status, IncidentStatus.Resolved))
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

    private Task SaveAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);

    /// <summary>Fixed-length key (SHA-256 of the identifying triple), so it fits deployments.idempotency_key.</summary>
    internal static string DeploymentKey(string app, string revision, string imageTag)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{app}|{revision}|{imageTag}"));
        return "argocd:" + Convert.ToHexStringLower(digest);
    }
}
