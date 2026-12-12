using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>
/// Incident commands used by the monitoring agent (/internal/incidents). Every write enqueues an incidents.events
/// outbox row in the same SaveChanges as the domain change; OutboxPublisher delivers it to Redis.
/// </summary>
public sealed class IncidentService(
    KentOpsDbContext db,
    IIncidentNumberSource numbers,
    TimeProvider clock)
{
    public async Task<IReadOnlyList<IncidentDto>> ListAsync(IncidentStatus? status, CancellationToken cancellationToken)
    {
        var query = db.Incidents.AsNoTracking().Include(i => i.Links).AsQueryable();
        if (status is not null)
        {
            query = query.Where(i => i.Status == status.Value);
        }

        var incidents = await query
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Number)
            .ToListAsync(cancellationToken);
        return incidents.Select(ToDto).ToList();
    }

    public async Task<IncidentDto> CreateAsync(CreateIncidentRequest request, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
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
        var alerts = await LoadAlertsAsync(alertIds, cancellationToken);

        var now = clock.GetUtcNow();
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
        await db.SaveChangesAsync(cancellationToken);

        return ToDto(incident);
    }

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
        foreach (var alertId in alertIds.Where(id => !linked.Contains(id)))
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
        await db.SaveChangesAsync(cancellationToken);

        return ToDto(incident);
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
