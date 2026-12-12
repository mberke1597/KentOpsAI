using System.Globalization;
using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>Filters of GET /bff/incidents. Null means "not filtered".</summary>
public sealed record IncidentListFilter(string? Team, string? Service, IncidentStatus? Status, Severity? Severity, int Limit);

/// <summary>
/// Read models of the web UI for incidents, their timeline and artifacts, the alert-to-incident resolver and fix PRs.
/// Everything is computed from stored rows; sections the BFF does not store yet are null or empty (see the README).
/// </summary>
public sealed class IncidentReadService(KentOpsDbContext db)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    private const int PageSize = 200;

    /// <summary>Deployments this long before the incident are shown in its timeline (likely cause).</summary>
    private static readonly TimeSpan DeployLookback = TimeSpan.FromMinutes(60);

    public static string DisplayIdOf(int number) => "INC-" + number.ToString("D4", CultureInfo.InvariantCulture);

    /// <summary>Newest first. The service filter is applied in memory (services is a jsonb list), paging until the limit is met.</summary>
    public async Task<IReadOnlyList<BffIncidentSummaryDto>> ListAsync(IncidentListFilter filter, CancellationToken cancellationToken)
    {
        var picked = new List<Incident>();
        for (var skip = 0; picked.Count < filter.Limit; skip += PageSize)
        {
            var query = db.Incidents.AsNoTracking().AsQueryable();
            if (filter.Status is { } status)
            {
                query = query.Where(i => i.Status == status);
            }
            if (filter.Severity is { } severity)
            {
                query = query.Where(i => i.Severity == severity);
            }
            if (filter.Team is not null)
            {
                query = query.Where(i => i.Team == filter.Team);
            }

            var page = await query
                .OrderByDescending(i => i.CreatedAt)
                .ThenByDescending(i => i.Number)
                .Skip(skip)
                .Take(PageSize)
                .ToListAsync(cancellationToken);
            foreach (var incident in page)
            {
                if (filter.Service is null || incident.Services.Contains(filter.Service, StringComparer.Ordinal))
                {
                    picked.Add(incident);
                    if (picked.Count == filter.Limit)
                    {
                        break;
                    }
                }
            }
            if (page.Count < PageSize)
            {
                break;
            }
        }

        return await SummariesAsync(picked, cancellationToken);
    }

    /// <summary>Incident detail with alerts and the v1 sections. Null when the id is unknown.</summary>
    public async Task<BffIncidentDetailDto?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var incident = await LoadWithAlertsAsync(id, cancellationToken);
        if (incident is null)
        {
            return null;
        }

        var summary = (await SummariesAsync([incident], cancellationToken))[0];
        var alerts = AlertViews(incident);
        var affected = await AffectedServicesAsync(incident, cancellationToken);
        var evidence = await EvidenceRowsAsync(id, cancellationToken);
        var suggestion = await LatestSuggestionAsync(id, cancellationToken);
        var fixPrs = await db.FixPrs.AsNoTracking()
            .Where(f => f.IncidentId == id)
            .OrderByDescending(f => f.CreatedAt)
            .ToListAsync(cancellationToken);
        var postmortem = await db.Postmortems.AsNoTracking()
            .Where(p => p.IncidentId == id)
            .OrderByDescending(p => p.CreatedAt)
            .Select(p => p.Markdown)
            .FirstOrDefaultAsync(cancellationToken);
        var timeline = await BuildTimelineAsync(incident, cancellationToken);
        var fixPrViews = await ToFixPrViewsAsync(fixPrs, cancellationToken);

        return new BffIncidentDetailDto(
            summary.Id, summary.Number, summary.DisplayId, summary.Status, summary.Title, summary.Team,
            summary.Services, summary.Severity, summary.CreatedAt, summary.UpdatedAt, summary.ResolvedAt,
            summary.LatestAnalysis, summary.SummaryTr, summary.UsersAffected, summary.AlertCount, summary.FixPrState,
            alerts,
            affected,
            evidence,
            timeline,
            suggestion,
            fixPrViews,
            postmortem,
            incident.ResolvedAt is { } resolved ? (resolved - incident.CreatedAt).TotalMinutes : null);
    }

    /// <summary>Oldest first. Null when the incident is unknown.</summary>
    public async Task<IReadOnlyList<BffTimelineEntryDto>?> TimelineAsync(Guid id, CancellationToken cancellationToken)
    {
        var incident = await LoadWithAlertsAsync(id, cancellationToken);
        return incident is null ? null : await BuildTimelineAsync(incident, cancellationToken);
    }

    /// <summary>Masked evidence, oldest first. Null when the incident is unknown.</summary>
    public async Task<IReadOnlyList<BffEvidenceItemDto>?> EvidenceAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await db.Incidents.AnyAsync(i => i.Id == id, cancellationToken))
        {
            return null;
        }
        return await EvidenceRowsAsync(id, cancellationToken);
    }

    /// <summary>Latest suggestion set. Null when the incident is unknown or has none.</summary>
    public Task<SuggestionDto?> SuggestionAsync(Guid id, CancellationToken cancellationToken) =>
        LatestSuggestionAsync(id, cancellationToken);

    /// <summary>Latest incident linked to any alert with this fingerprint (Grafana link resolver). Null when none.</summary>
    public async Task<BffAlertIncidentRefDto?> ResolveAlertIncidentAsync(string fingerprint, CancellationToken cancellationToken)
    {
        var match = await db.Incidents.AsNoTracking()
            .Where(i => i.Links.Any(l => l.Alert!.Fingerprint == fingerprint))
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Number)
            .Select(i => new { i.Id, i.Number })
            .FirstOrDefaultAsync(cancellationToken);
        return match is null ? null : new BffAlertIncidentRefDto(match.Id, match.Number);
    }

    /// <summary>Fix PRs newest first, filtered by public state (waiting, merged, closed), service and incident.</summary>
    public async Task<IReadOnlyList<BffFixPrDto>> ListFixPrsAsync(
        FixPrStatus? status,
        string? service,
        Guid? incidentId,
        CancellationToken cancellationToken)
    {
        var query = db.FixPrs.AsNoTracking().AsQueryable();
        if (status is { } state)
        {
            query = query.Where(f => f.Status == state);
        }
        if (service is not null)
        {
            query = query.Where(f => f.Service == service);
        }
        if (incidentId is { } incident)
        {
            query = query.Where(f => f.IncidentId == incident);
        }

        var rows = await query
            .OrderByDescending(f => f.CreatedAt)
            .ThenByDescending(f => f.Number)
            .ToListAsync(cancellationToken);
        return await ToFixPrViewsAsync(rows, cancellationToken);
    }

    /// <summary>Maps the public fix PR state to the stored status. Throws a 400 for an unknown value.</summary>
    public static FixPrStatus? ParseFixPrState(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim() switch
        {
            "waiting" => FixPrStatus.Open,
            "merged" => FixPrStatus.Merged,
            "closed" => FixPrStatus.Closed,
            _ => throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["state"] = ["state must be one of waiting, merged, closed."],
            }),
        };
    }

    /// <summary>Maps a stored fix PR status to its public value (the contract calls an open PR "waiting").</summary>
    public static string PublicFixPrState(FixPrStatus status) => status switch
    {
        FixPrStatus.Open => "waiting",
        FixPrStatus.Merged => "merged",
        _ => "closed",
    };

    public static Severity? ParseSeverity(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim().ToLowerInvariant();
        return text switch
        {
            "info" => Severity.Info,
            "warning" => Severity.Warning,
            "critical" => Severity.Critical,
            _ => throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["severity"] = ["severity must be one of info, warning, critical."],
            }),
        };
    }

    private async Task<Incident?> LoadWithAlertsAsync(Guid id, CancellationToken cancellationToken) =>
        await db.Incidents.AsNoTracking()
            .Include(i => i.Links).ThenInclude(l => l.Alert)
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);

    private static List<AlertViewDto> AlertViews(Incident incident) => incident.Links
        .Where(l => l.Alert is not null)
        .Select(l => l.Alert!)
        .OrderBy(a => a.StartsAt)
        .Select(a => new AlertViewDto(a.Id, a.Alertname, a.Service, a.Severity, a.Status, a.StartsAt, a.Summary))
        .ToList();

    private async Task<List<BffIncidentSummaryDto>> SummariesAsync(IReadOnlyCollection<Incident> incidents, CancellationToken cancellationToken)
    {
        var ids = incidents.Select(i => i.Id).ToList();

        var analyses = new Dictionary<Guid, BffAnalysisViewDto>();
        if (ids.Count > 0)
        {
            var rows = await db.Analyses.AsNoTracking()
                .Where(a => ids.Contains(a.IncidentId))
                .OrderByDescending(a => a.CreatedAt)
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                analyses.TryAdd(row.IncidentId, ToAnalysisView(row));
            }
        }

        var alertCounts = await db.IncidentAlerts.AsNoTracking()
            .Where(l => ids.Contains(l.IncidentId))
            .GroupBy(l => l.IncidentId)
            .Select(g => new { IncidentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.IncidentId, x => x.Count, cancellationToken);

        var fixStates = new Dictionary<Guid, string>();
        if (ids.Count > 0)
        {
            var rows = await db.FixPrs.AsNoTracking()
                .Where(f => ids.Contains(f.IncidentId))
                .OrderByDescending(f => f.CreatedAt)
                .Select(f => new { f.IncidentId, f.Status })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                fixStates.TryAdd(row.IncidentId, PublicFixPrState(row.Status));
            }
        }

        return incidents.Select(i =>
        {
            analyses.TryGetValue(i.Id, out var latest);
            return new BffIncidentSummaryDto(
                i.Id,
                i.Number,
                DisplayIdOf(i.Number),
                i.Status,
                i.Title,
                i.Team,
                i.Services,
                i.Severity,
                i.CreatedAt,
                i.UpdatedAt,
                i.ResolvedAt,
                latest,
                latest?.PlainSummaryTr,
                UsersAffected: null,
                AlertCount: alertCounts.GetValueOrDefault(i.Id),
                FixPrState: fixStates.GetValueOrDefault(i.Id));
        }).ToList();
    }

    private async Task<List<BffServiceRefDto>> AffectedServicesAsync(Incident incident, CancellationToken cancellationToken)
    {
        var names = incident.Services.Distinct(StringComparer.Ordinal).ToList();
        var displayNames = await db.Services.AsNoTracking()
            .Where(s => names.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.DisplayName, cancellationToken);

        // Derived from this incident only: resolved is ok, an open critical incident is bad, any other open one is warn.
        var status = incident.Status == IncidentStatus.Resolved
            ? "ok"
            : incident.Severity == Severity.Critical ? "bad" : "warn";
        return names
            .Select(n => new BffServiceRefDto(n, displayNames.GetValueOrDefault(n) ?? n, status))
            .ToList();
    }

    private async Task<List<BffEvidenceItemDto>> EvidenceRowsAsync(Guid incidentId, CancellationToken cancellationToken)
    {
        var rows = await db.EvidenceItems.AsNoTracking()
            .Where(e => e.IncidentId == incidentId)
            .OrderBy(e => e.Ts)
            .ThenBy(e => e.EvidenceId)
            .ToListAsync(cancellationToken);
        return rows.Select(e => new BffEvidenceItemDto(
            e.EvidenceId,
            WireKind(e.Kind),
            e.Source,
            e.Query,
            e.Excerpt,
            e.Ts,
            GrafanaUrl: null)).ToList();
    }

    private async Task<SuggestionDto?> LatestSuggestionAsync(Guid incidentId, CancellationToken cancellationToken)
    {
        var suggestion = await db.Suggestions.AsNoTracking()
            .Where(s => s.IncidentId == incidentId)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return suggestion is null ? null : IncidentArtifactService.ToDto(suggestion);
    }

    private async Task<List<BffFixPrDto>> ToFixPrViewsAsync(IReadOnlyCollection<FixPr> rows, CancellationToken cancellationToken)
    {
        var incidentIds = rows.Select(r => r.IncidentId).Distinct().ToList();
        var incidents = await db.Incidents.AsNoTracking()
            .Where(i => incidentIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, cancellationToken);
        return rows.Select(f => ToFixPrView(f, incidents.GetValueOrDefault(f.IncidentId))).ToList();
    }

    private static BffFixPrDto ToFixPrView(FixPr f, Incident? incident) => new(
        f.Id,
        f.Number,
        f.Title ?? f.ChangeSummary,
        f.Repo,
        f.Branch,
        f.Kind == FixPrKind.ImageRevert ? "image_revert" : "config_change",
        f.Service ?? incident?.Services.FirstOrDefault() ?? string.Empty,
        incident?.Team ?? string.Empty,
        f.IncidentId,
        incident?.Number,
        PublicFixPrState(f.Status),
        Approver: f.Status == FixPrStatus.Merged ? f.Approver : null,
        f.Url,
        f.ChangeSummary,
        f.CreatedAt,
        MergedAt: f.Status == FixPrStatus.Merged ? f.MergedAt ?? f.UpdatedAt : null,
        ClosedAt: f.Status == FixPrStatus.Closed ? f.UpdatedAt : null,
        SyncedAt: null);

    /// <summary>
    /// Timeline from stored rows. Evidence, sync events and skill cards have no timeline type in the contract's
    /// list or no stored source yet, so they are not listed here.
    /// </summary>
    private async Task<IReadOnlyList<BffTimelineEntryDto>> BuildTimelineAsync(Incident incident, CancellationToken cancellationToken)
    {
        var id = incident.Id;
        var analyses = await db.Analyses.AsNoTracking().Where(a => a.IncidentId == id).ToListAsync(cancellationToken);
        var suggestions = await db.Suggestions.AsNoTracking().Where(s => s.IncidentId == id).ToListAsync(cancellationToken);
        var fixPrs = await db.FixPrs.AsNoTracking().Where(f => f.IncidentId == id).ToListAsync(cancellationToken);
        var feedback = await db.Feedback.AsNoTracking().Where(f => f.IncidentId == id).ToListAsync(cancellationToken);

        var windowEnd = incident.ResolvedAt ?? incident.UpdatedAt;
        var windowStart = incident.CreatedAt - DeployLookback;
        var services = incident.Services;
        var deployments = await db.Deployments.AsNoTracking()
            .Where(d => services.Contains(d.Service) && d.DeployedAt >= windowStart && d.DeployedAt <= windowEnd)
            .ToListAsync(cancellationToken);

        var entries = new List<BffTimelineEntryDto>
        {
            new(incident.CreatedAt, "incident_created", "Olay açıldı", incident.Title, "system"),
        };
        foreach (var alert in incident.Links.Select(l => l.Alert).Where(a => a is not null).OrderBy(a => a!.StartsAt))
        {
            entries.Add(new(alert!.StartsAt, "alert_firing", $"Alarm: {alert.Alertname} ({alert.Service})", alert.Summary, "system"));
        }
        foreach (var deployment in deployments)
        {
            entries.Add(new(
                deployment.DeployedAt,
                "deploy",
                $"{deployment.Service} {deployment.ImageTag} yayınlandı",
                deployment.PreviousImageTag is null ? null : $"Önceki sürüm: {deployment.PreviousImageTag}",
                deployment.Source switch
                {
                    DeploymentSource.Argocd => "release-bot",
                    DeploymentSource.Chaos => "system",
                    _ => "operator",
                }));
        }
        foreach (var analysis in analyses)
        {
            entries.Add(new(analysis.CreatedAt, "analysis_ready", "Kök neden analizi hazır", analysis.PlainSummaryTr, "ai"));
        }
        foreach (var suggestion in suggestions)
        {
            entries.Add(new(suggestion.CreatedAt, "suggestion_ready", $"Öneri hazır ({suggestion.Steps.Count} adım)", null, "ai"));
        }
        foreach (var fixPr in fixPrs)
        {
            entries.Add(new(fixPr.CreatedAt, "fix_pr_opened", $"Düzeltme PR'ı açıldı: #{fixPr.Number}", fixPr.ChangeSummary, "ai"));
            if (fixPr.Status == FixPrStatus.Merged)
            {
                entries.Add(new(fixPr.MergedAt ?? fixPr.UpdatedAt, "fix_pr_merged", $"Düzeltme PR'ı birleştirildi: #{fixPr.Number}", fixPr.Approver is { } who ? $"Onaylayan: {who}" : null, "operator"));
            }
        }
        if (incident.ResolvedAt is { } resolvedAt)
        {
            entries.Add(new(resolvedAt, "incident_resolved", "Olay çözüldü", null, "system"));
        }
        if (incident.FirstOperatorActionAt is { } firstAction)
        {
            entries.Add(new(firstAction, "operator_action", "Operatör ilk müdahaleyi yaptı", null, "operator"));
        }
        foreach (var row in feedback)
        {
            entries.Add(new(row.CreatedAt, "feedback", FeedbackTitle(row.Verdict), row.Comment, "operator"));
        }

        // Stable sort: entries with the same timestamp keep the order they were added in.
        return entries
            .Select((entry, index) => (entry, index))
            .OrderBy(x => x.entry.Ts)
            .ThenBy(x => x.index)
            .Select(x => x.entry)
            .ToList();
    }

    private static string FeedbackTitle(string verdict) => verdict switch
    {
        "correct" => "Analiz doğru olarak işaretlendi",
        "wrong" => "Analiz yanlış olarak işaretlendi",
        "corrected" => "Analiz düzeltildi",
        _ => "Geri bildirim",
    };

    private static string WireKind(EvidenceKind kind) => kind switch
    {
        EvidenceKind.InfraEvent => "infra_event",
        EvidenceKind.ChangeEvent => "change_event",
        EvidenceKind.PastIncident => "past_incident",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private static BffAnalysisViewDto ToAnalysisView(Analysis a) => new(
        a.Id,
        a.Hypothesis,
        a.PlainSummaryTr,
        a.Confidence,
        a.NeedsReview,
        a.Model,
        a.CreatedAt,
        RootCauseCategory: null,
        a.EvidenceIds,
        a.AgentRunId);
}
