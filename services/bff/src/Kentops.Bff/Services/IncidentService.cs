using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>Result of CreateAsync: Created is false when an existing incident was returned for the same dedupe key.</summary>
public sealed record CreateIncidentResult(IncidentDto Incident, bool Created);

/// <summary>
/// Serializes incident creation inside one BFF process, so two concurrent requests with the same dedupe key do not both
/// insert. Across replicas the unique index on incidents.dedupe_key is the guard.
/// </summary>
public sealed class IncidentCreationGate
{
    public SemaphoreSlim Lock { get; } = new(1, 1);
}

/// <summary>
/// Incident commands used by the monitoring agent (/internal/incidents). Every write enqueues an incidents.events
/// outbox row in the same SaveChanges as the domain change; OutboxPublisher delivers it to Redis.
/// </summary>
public sealed class IncidentService(
    KentOpsDbContext db,
    IIncidentNumberSource numbers,
    IncidentCreationGate creationGate,
    TimeProvider clock)
{
    private const int MaxIdempotencyKeyLength = 200;

    /// <summary>Lists incidents newest first. <paramref name="since"/> keeps incidents updated at or after that time.</summary>
    public async Task<IReadOnlyList<IncidentDto>> ListAsync(IncidentStatus? status, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var query = db.Incidents.AsNoTracking().Include(i => i.Links).AsQueryable();
        if (status is not null)
        {
            query = query.Where(i => i.Status == status.Value);
        }
        if (since is not null)
        {
            query = query.Where(i => i.UpdatedAt >= since.Value);
        }

        var incidents = await query
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Number)
            .ToListAsync(cancellationToken);
        return incidents.Select(ToDto).ToList();
    }

    /// <summary>
    /// Creates an incident (201) or, when the dedupe key already exists, returns the existing incident (200) without a
    /// second row or event. The dedupe key is:
    /// - "key:" + the X-Idempotency-Key header value, when the header is present (the client chooses the scope);
    /// - otherwise "auto:" + lowercase hex SHA-256 of
    ///   "v1|alerts=" + the distinct alert ids, sorted, in "D" format and joined by ',' +
    ///   "|rule=" + correlation.rule (trimmed) +
    ///   "|bucket=" + floor(unixSeconds / max(correlation.windowSec, 1)).
    ///   So the same alert set and rule inside the same window bucket map to one incident. Title, team, services and
    ///   deployId are not part of the key.
    /// The unique index incidents.dedupe_key is the cross-replica guard; a unique violation is resolved to the row that won.
    /// </summary>
    public async Task<CreateIncidentResult> CreateAsync(CreateIncidentRequest request, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        idempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
        if (idempotencyKey is { Length: > MaxIdempotencyKeyLength })
        {
            errors.Add("X-Idempotency-Key", $"header must be at most {MaxIdempotencyKeyLength} characters.");
        }
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            errors.Add("title", "title is required.");
        }
        if (string.IsNullOrWhiteSpace(request.Team))
        {
            errors.Add("team", "team is required.");
        }
        if (request.Services is null || request.Services.Count == 0)
        {
            errors.Add("services", "at least one service is required.");
        }
        else if (request.Services.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add("services", "service names must not be empty.");
        }
        if (request.AlertIds is null)
        {
            errors.Add("alertIds", "alertIds is required.");
        }
        if (request.Correlation is null)
        {
            errors.Add("correlation", "correlation is required.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.Correlation.Rule))
            {
                errors.Add("correlation.rule", "rule is required.");
            }
            if (request.Correlation.WindowSec < 0)
            {
                errors.Add("correlation.windowSec", "windowSec must not be negative.");
            }
        }
        if (errors.HasErrors)
        {
            throw ApiException.Validation(errors.ToDictionary());
        }

        var alertIds = request.AlertIds!.Distinct().ToList();
        var now = clock.GetUtcNow();
        var dedupeKey = idempotencyKey is not null
            ? "key:" + idempotencyKey
            : AutoDedupeKey(alertIds, request.Correlation!.Rule.Trim(), request.Correlation.WindowSec, now);

        await creationGate.Lock.WaitAsync(cancellationToken);
        try
        {
            var existing = await FindByDedupeKeyAsync(dedupeKey, cancellationToken);
            if (existing is not null)
            {
                return new CreateIncidentResult(ToDto(existing), Created: false);
            }

            var alerts = await LoadAlertsAsync(alertIds, cancellationToken);
            var incident = new Incident
            {
                Id = Guid.NewGuid(),
                Number = await numbers.NextAsync(cancellationToken),
                Status = IncidentStatus.Open,
                Title = request.Title!.Trim(),
                Team = request.Team!.Trim(),
                Services = request.Services!.ToList(),
                Severity = request.Severity ?? SeverityRules.MaxOr(alerts.Select(a => a.Severity), Severity.Warning),
                Correlation = request.Correlation,
                DedupeKey = dedupeKey,
                CreatedAt = now,
                UpdatedAt = now,
            };
            foreach (var alertId in alertIds)
            {
                incident.Links.Add(new IncidentAlert { IncidentId = incident.Id, AlertId = alertId });
            }

            db.Incidents.Add(incident);
            db.Outbox.Add(OutboxMessageFactory.Create(
                StreamNames.IncidentsEvents,
                StreamSchemas.IncidentEvent,
                StreamSchemas.IncidentCreated,
                IncidentEventV1.From(incident),
                now));
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
            {
                // Another replica inserted the same dedupe key first. The rolled-back outbox row is not written.
                db.ChangeTracker.Clear();
                var winner = await FindByDedupeKeyAsync(dedupeKey, cancellationToken);
                if (winner is null)
                {
                    throw;
                }
                return new CreateIncidentResult(ToDto(winner), Created: false);
            }

            return new CreateIncidentResult(ToDto(incident), Created: true);
        }
        finally
        {
            creationGate.Lock.Release();
        }
    }

    /// <summary>
    /// Links alerts to an incident (200). Alerts that are already linked are ignored: when nothing is new, nothing is
    /// written and no incident.updated event is published, so repeating the call is a no-op.
    /// </summary>
    public async Task<IncidentDto> AddAlertsAsync(Guid incidentId, AddAlertsRequest request, CancellationToken cancellationToken)
    {
        if (request.AlertIds is null || request.AlertIds.Count == 0)
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["alertIds"] = ["at least one alert id is required."],
            });
        }

        var incident = await db.Incidents.Include(i => i.Links).FirstOrDefaultAsync(i => i.Id == incidentId, cancellationToken)
            ?? throw ApiException.NotFound("Incident");

        var alertIds = request.AlertIds.Distinct().ToList();
        await LoadAlertsAsync(alertIds, cancellationToken);

        var linked = incident.Links.Select(l => l.AlertId).ToHashSet();
        var newAlertIds = alertIds.Where(id => !linked.Contains(id)).ToList();
        if (newAlertIds.Count == 0)
        {
            return ToDto(incident);
        }

        foreach (var alertId in newAlertIds)
        {
            incident.Links.Add(new IncidentAlert { IncidentId = incident.Id, AlertId = alertId });
        }
        var now = clock.GetUtcNow();
        incident.Touch(now);
        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            StreamSchemas.IncidentUpdated,
            IncidentEventV1.From(incident),
            now));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            // A concurrent request linked the same alert first (incident_alerts primary key). Return the stored state.
            db.ChangeTracker.Clear();
            var current = await db.Incidents.AsNoTracking().Include(i => i.Links).FirstAsync(i => i.Id == incidentId, cancellationToken);
            return ToDto(current);
        }

        return ToDto(incident);
    }

    /// <summary>Incident state and linked alert ids (never raw evidence). 404 for an unknown id.</summary>
    public async Task<IncidentDto> GetAsync(Guid incidentId, CancellationToken cancellationToken)
    {
        var incident = await db.Incidents.AsNoTracking().Include(i => i.Links)
            .FirstOrDefaultAsync(i => i.Id == incidentId, cancellationToken)
            ?? throw ApiException.NotFound("Incident");
        return ToDto(incident);
    }

    /// <summary>
    /// Changes status, severity and/or title. A status change must pass <see cref="IncidentStatusRules.CanTransition"/>
    /// (422 otherwise). The first move to resolved sets ResolvedAt and publishes incident.resolved; any other real change
    /// publishes incident.updated. A request that changes nothing returns 200 and publishes nothing.
    /// </summary>
    public async Task<IncidentDto> PatchAsync(Guid incidentId, PatchIncidentRequest request, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        if (request.Status is null && request.Severity is null && request.Title is null)
        {
            errors.Add("body", "at least one of status, severity or title is required.");
        }
        if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title))
        {
            errors.Add("title", "title must not be empty.");
        }
        FieldChecks.ThrowIfInvalid(errors);

        var incident = await db.Incidents.Include(i => i.Links)
            .FirstOrDefaultAsync(i => i.Id == incidentId, cancellationToken)
            ?? throw ApiException.NotFound("Incident");

        if (request.Status is { } target && !IncidentStatusRules.CanTransition(incident.Status, target))
        {
            throw ApiException.Unprocessable(
                "Invalid status transition",
                $"status cannot move from {incident.Status.ToString().ToLowerInvariant()} to {target.ToString().ToLowerInvariant()}.");
        }

        var changed = false;
        var resolvedNow = false;
        if (request.Status is { } newStatus && newStatus != incident.Status)
        {
            incident.Status = newStatus;
            changed = true;
            if (newStatus == IncidentStatus.Resolved)
            {
                resolvedNow = true;
            }
        }
        if (request.Severity is { } newSeverity && newSeverity != incident.Severity)
        {
            incident.Severity = newSeverity;
            changed = true;
        }
        if (request.Title is not null && request.Title.Trim() != incident.Title)
        {
            incident.Title = request.Title.Trim();
            changed = true;
        }
        if (!changed)
        {
            return ToDto(incident);
        }

        var now = clock.GetUtcNow();
        if (resolvedNow)
        {
            incident.ResolvedAt = now;
        }
        incident.Touch(now);
        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            resolvedNow ? StreamSchemas.IncidentResolved : StreamSchemas.IncidentUpdated,
            IncidentEventV1.From(incident),
            now));
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(incident);
    }

    private async Task<Incident?> FindByDedupeKeyAsync(string dedupeKey, CancellationToken cancellationToken) =>
        await db.Incidents.Include(i => i.Links).FirstOrDefaultAsync(i => i.DedupeKey == dedupeKey, cancellationToken);

    internal static string AutoDedupeKey(IEnumerable<Guid> alertIds, string rule, int windowSec, DateTimeOffset now)
    {
        var bucket = now.ToUnixTimeSeconds() / Math.Max(windowSec, 1);
        var sortedIds = alertIds.Select(id => id.ToString("D")).Order(StringComparer.Ordinal);
        var canonical = $"v1|alerts={string.Join(',', sortedIds)}|rule={rule}|bucket={bucket}";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
        return "auto:" + Convert.ToHexStringLower(hash);
    }

    public async Task<AnalysisDto> AddAnalysisAsync(Guid incidentId, CreateAnalysisRequest request, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        if (string.IsNullOrWhiteSpace(request.Hypothesis))
        {
            errors.Add("hypothesis", "hypothesis is required.");
        }
        if (string.IsNullOrWhiteSpace(request.PlainSummaryTr))
        {
            errors.Add("plainSummaryTr", "plainSummaryTr is required.");
        }
        if (request.Confidence is null)
        {
            errors.Add("confidence", "confidence is required.");
        }
        else if (!AnalysisRules.IsValidConfidence(request.Confidence.Value))
        {
            errors.Add("confidence", "confidence must be between 0 and 1.");
        }
        if (request.NeedsReview is null)
        {
            errors.Add("needsReview", "needsReview is required.");
        }
        if (string.IsNullOrWhiteSpace(request.Model))
        {
            errors.Add("model", "model is required.");
        }
        if (errors.HasErrors)
        {
            throw ApiException.Validation(errors.ToDictionary());
        }

        var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, cancellationToken)
            ?? throw ApiException.NotFound("Incident");

        var now = clock.GetUtcNow();
        var analysis = new Analysis
        {
            Id = Guid.NewGuid(),
            IncidentId = incident.Id,
            Hypothesis = request.Hypothesis!.Trim(),
            PlainSummaryTr = request.PlainSummaryTr!.Trim(),
            Confidence = request.Confidence!.Value,
            NeedsReview = request.NeedsReview!.Value,
            EvidenceIds = request.EvidenceIds?.ToList() ?? new List<string>(),
            Model = request.Model!.Trim(),
            AgentRunId = request.AgentRunId,
            CreatedAt = now,
        };

        db.Analyses.Add(analysis);
        incident.Status = IncidentStatus.Analyzing;
        incident.Touch(now);
        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            StreamSchemas.AnalysisReady,
            IncidentEventV1.From(incident, analysis),
            now));
        await db.SaveChangesAsync(cancellationToken);

        return ToDto(analysis);
    }

    private async Task<List<Alert>> LoadAlertsAsync(IReadOnlyCollection<Guid> alertIds, CancellationToken cancellationToken)
    {
        if (alertIds.Count == 0)
        {
            return [];
        }

        var found = await db.Alerts.AsNoTracking()
            .Where(a => alertIds.Contains(a.Id))
            .ToListAsync(cancellationToken);
        if (found.Count != alertIds.Count)
        {
            var known = found.Select(a => a.Id).ToHashSet();
            var missing = alertIds.Where(id => !known.Contains(id)).Select(id => id.ToString()).ToArray();
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["alertIds"] = [$"unknown alert ids: {string.Join(", ", missing)}"],
            });
        }
        return found;
    }

    internal static IncidentDto ToDto(Incident incident) => new(
        incident.Id,
        incident.Number,
        incident.Status,
        incident.Title,
        incident.Team,
        incident.Services,
        incident.Severity,
        incident.AlertIds.ToList(),
        incident.CreatedAt,
        incident.UpdatedAt);

    internal static AnalysisDto ToDto(Analysis analysis) => new(
        analysis.Id,
        analysis.IncidentId,
        analysis.Hypothesis,
        analysis.PlainSummaryTr,
        analysis.Confidence,
        analysis.NeedsReview,
        analysis.EvidenceIds,
        analysis.Model,
        analysis.AgentRunId,
        analysis.CreatedAt);
}
