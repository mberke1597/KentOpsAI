using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>Read models for the web UI (/bff/incidents).</summary>
public sealed class BffQueries(KentOpsDbContext db)
{
    public async Task<IReadOnlyList<IncidentSummaryDto>> ListIncidentsAsync(IncidentStatus? status, CancellationToken cancellationToken)
    {
        var query = db.Incidents.AsNoTracking().AsQueryable();
        if (status is not null)
        {
            query = query.Where(i => i.Status == status.Value);
        }

        var incidents = await query
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Number)
            .ToListAsync(cancellationToken);

        var latest = await LatestAnalysesAsync(incidents.Select(i => i.Id).ToList(), cancellationToken);
        return incidents.Select(i => ToSummary(i, latest.GetValueOrDefault(i.Id))).ToList();
    }

    public async Task<IncidentDetailDto?> GetIncidentAsync(Guid id, CancellationToken cancellationToken)
    {
        var incident = await db.Incidents.AsNoTracking()
            .Include(i => i.Links).ThenInclude(l => l.Alert)
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (incident is null)
        {
            return null;
        }

        var latest = await LatestAnalysesAsync([id], cancellationToken);
        var summary = ToSummary(incident, latest.GetValueOrDefault(id));
        var alerts = incident.Links
            .Where(l => l.Alert is not null)
            .Select(l => l.Alert!)
            .OrderBy(a => a.StartsAt)
            .Select(a => new AlertViewDto(a.Id, a.Alertname, a.Service, a.Severity, a.Status, a.StartsAt, a.Summary))
            .ToList();

        return new IncidentDetailDto(
            summary.Id, summary.Number, summary.Status, summary.Title, summary.Team, summary.Services,
            summary.Severity, summary.CreatedAt, summary.UpdatedAt, summary.LatestAnalysis, alerts);
    }

    /// <summary>Newest analysis per incident, computed with one query for the given incident ids.</summary>
    private async Task<Dictionary<Guid, AnalysisViewDto>> LatestAnalysesAsync(IReadOnlyCollection<Guid> incidentIds, CancellationToken cancellationToken)
    {
        if (incidentIds.Count == 0)
        {
            return new();
        }

        var rows = await db.Analyses.AsNoTracking()
            .Where(a => incidentIds.Contains(a.IncidentId))
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(cancellationToken);

        var result = new Dictionary<Guid, AnalysisViewDto>();
        foreach (var a in rows)
        {
            result.TryAdd(a.IncidentId, new AnalysisViewDto(
                a.Id, a.Hypothesis, a.PlainSummaryTr, a.Confidence, a.NeedsReview, a.Model, a.CreatedAt));
        }
        return result;
    }

    private static IncidentSummaryDto ToSummary(Incident i, AnalysisViewDto? latest) => new(
        i.Id, i.Number, i.Status, i.Title, i.Team, i.Services, i.Severity, i.CreatedAt, i.UpdatedAt, latest);
}
