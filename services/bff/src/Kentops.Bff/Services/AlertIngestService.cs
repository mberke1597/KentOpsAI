using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>An Alertmanager alert after validation and normalization (alert.v1 fields).</summary>
public sealed record NormalizedAlert(
    string Fingerprint,
    AlertStatus Status,
    DateTimeOffset StartsAt,
    DateTimeOffset? EndsAt,
    string Alertname,
    string Service,
    string Team,
    Severity Severity,
    Dictionary<string, string> Labels,
    Dictionary<string, string> Annotations);

/// <summary>
/// Stores Alertmanager alerts and publishes alert.firing / alert.resolved to alerts.in.
/// Dedupe key: (fingerprint, startsAt). A repeated firing alert is not stored or published again.
/// A resolved alert updates the stored row and is published with the same alertId.
/// Events go through the outbox (same SaveChanges as the alert rows), see OutboxPublisher.
/// After alerts resolve, the incidents they belong to are checked for resolution (IncidentResolver).
/// </summary>
public sealed class AlertIngestService(KentOpsDbContext db, TimeProvider clock)
{
    private static readonly string[] SeverityValues = ["info", "warning", "critical"];

    public async Task<int> IngestAsync(AlertmanagerWebhook webhook, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        if (string.IsNullOrWhiteSpace(webhook.Version))
        {
            errors.Add("version", "version is required.");
        }
        if (webhook.Alerts is null)
        {
            errors.Add("alerts", "alerts is required.");
        }

        var normalized = new List<NormalizedAlert>();
        if (webhook.Alerts is not null)
        {
            for (var i = 0; i < webhook.Alerts.Count; i++)
            {
                var alert = Normalize(webhook.Alerts[i], $"alerts[{i}]", errors);
                if (alert is not null)
                {
                    normalized.Add(alert);
                }
            }
        }

        if (errors.HasErrors)
        {
            throw ApiException.Validation(errors.ToDictionary());
        }

        await StoreAndPublishAsync(normalized, cancellationToken);
        return normalized.Count;
    }

    private async Task StoreAndPublishAsync(IReadOnlyList<NormalizedAlert> alerts, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var known = new Dictionary<(string Fingerprint, DateTimeOffset StartsAt), Alert>();
        var events = new List<(Alert Alert, string Type)>();

        foreach (var incoming in alerts)
        {
            var startsAt = AlertRules.TruncateToMicroseconds(incoming.StartsAt);
            var key = (incoming.Fingerprint, startsAt);
            var existing = known.TryGetValue(key, out var cached)
                ? cached
                : await db.Alerts.FirstOrDefaultAsync(
                    a => a.Fingerprint == incoming.Fingerprint && a.StartsAt == startsAt,
                    cancellationToken);

            if (incoming.Status == AlertStatus.Firing)
            {
                if (existing is not null)
                {
                    continue; // repeated notification of a known firing alert: no new row, no event
                }

                var created = NewAlert(incoming, startsAt, now);
                db.Alerts.Add(created);
                known[key] = created;
                events.Add((created, StreamSchemas.AlertFiring));
                continue;
            }

            // resolved
            if (existing is null)
            {
                var created = NewAlert(incoming, startsAt, now);
                created.Status = AlertStatus.Resolved;
                created.EndsAt = incoming.EndsAt ?? now;
                db.Alerts.Add(created);
                known[key] = created;
                events.Add((created, StreamSchemas.AlertResolved));
            }
            else if (existing.Status != AlertStatus.Resolved)
            {
                existing.Resolve(incoming.EndsAt ?? now);
                known[key] = existing;
                events.Add((existing, StreamSchemas.AlertResolved));
            }
        }

        if (events.Count == 0)
        {
            return;
        }

        foreach (var (alert, type) in events)
        {
            db.Outbox.Add(OutboxMessageFactory.Create(StreamNames.AlertsIn, StreamSchemas.Alert, type, AlertV1.From(alert), now));
        }
        await db.SaveChangesAsync(cancellationToken);
        await ResolveIncidentsAsync(events.Where(e => e.Type == StreamSchemas.AlertResolved).Select(e => e.Alert.Id).ToList(), now, cancellationToken);
    }

    /// <summary>
    /// The last resolved alert of an incident may complete its resolution (see <see cref="IncidentResolver"/>). Runs after the
    /// alert rows are saved, so the resolver sees the new statuses.
    /// </summary>
    private async Task ResolveIncidentsAsync(IReadOnlyList<Guid> resolvedAlertIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (resolvedAlertIds.Count == 0)
        {
            return;
        }

        var incidents = await (from l in db.IncidentAlerts
                               join i in db.Incidents on l.IncidentId equals i.Id
                               where resolvedAlertIds.Contains(l.AlertId) && i.Status != IncidentStatus.Resolved
                               select i)
            .Distinct()
            .ToListAsync(cancellationToken);
        var resolver = new IncidentResolver(db);
        var any = false;
        foreach (var incident in incidents)
        {
            any |= await resolver.TryResolveAsync(incident, now, syncJustRecorded: false, cancellationToken);
        }
        if (any)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static Alert NewAlert(NormalizedAlert incoming, DateTimeOffset startsAt, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        Fingerprint = incoming.Fingerprint,
        Status = AlertStatus.Firing,
        Alertname = incoming.Alertname,
        Service = incoming.Service,
        Team = incoming.Team,
        Severity = incoming.Severity,
        StartsAt = startsAt,
        EndsAt = null,
        Labels = incoming.Labels,
        Annotations = incoming.Annotations,
        Value = null,
        ReceivedAt = now,
    };

    /// <summary>Validates one webhook alert and maps labels to the alert.v1 fields. Records field errors in <paramref name="errors"/>.</summary>
    internal static NormalizedAlert? Normalize(AlertmanagerAlert raw, string path, ErrorBag errors)
    {
        var before = errors.HasErrors;
        var fingerprint = raw.Fingerprint;
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            errors.Add($"{path}.fingerprint", "fingerprint is required.");
        }

        var status = ParseStatus(raw.Status);
        if (status is null)
        {
            errors.Add($"{path}.status", "status must be firing or resolved.");
        }

        if (raw.StartsAt is null)
        {
            errors.Add($"{path}.startsAt", "startsAt is required.");
        }

        var labels = raw.Labels;
        if (labels is null)
        {
            errors.Add($"{path}.labels", "labels is required.");
        }
        else
        {
            foreach (var name in AlertRules.RequiredLabels)
            {
                if (!labels.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
                {
                    errors.Add($"{path}.labels.{name}", $"label {name} is required.");
                }
            }
            if (labels.TryGetValue("severity", out var sev) && !SeverityValues.Contains(sev))
            {
                errors.Add($"{path}.labels.severity", "severity must be info, warning or critical.");
            }
        }

        if (errors.HasErrors != before || status is null || raw.StartsAt is null || labels is null)
        {
            return null;
        }

        var severity = Enum.Parse<Severity>(labels["severity"], ignoreCase: true);
        return new NormalizedAlert(
            Fingerprint: fingerprint!,
            Status: status.Value,
            StartsAt: raw.StartsAt.Value,
            EndsAt: raw.EndsAt,
            Alertname: labels["alertname"],
            Service: labels["service"],
            Team: labels["team"],
            Severity: severity,
            Labels: new Dictionary<string, string>(labels, StringComparer.Ordinal),
            Annotations: new Dictionary<string, string>(raw.Annotations ?? new(), StringComparer.Ordinal));
    }

    private static AlertStatus? ParseStatus(string? value) => value?.ToLowerInvariant() switch
    {
        "firing" => AlertStatus.Firing,
        "resolved" => AlertStatus.Resolved,
        _ => null,
    };
}
