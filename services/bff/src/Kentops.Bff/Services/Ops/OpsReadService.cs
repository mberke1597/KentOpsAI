using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Services.Prometheus;

namespace Kentops.Bff.Services.Ops;

/// <summary>
/// Read models of the executive dashboard: overview, services, topology, teams, agents and the executive summary.
/// Database data always answers; Prometheus signals are added when reachable. When it is not, metric fields fall back
/// to empty values and the status is folded from incidents only (see README, "Dayanıklılık").
/// </summary>
public sealed class OpsReadService(
    OpsCatalogReader catalogReader,
    ServiceMetricsReader metricsReader,
    IPrometheusClient prometheus,
    TimeProvider clock)
{
    /// <summary>Incidents resolved within this many days count towards the per-service MTTR and the detail list.</summary>
    public const int RecentDays = 30;

    /// <summary>Open incidents shown in the overview.</summary>
    public const int ActiveIncidentLimit = 10;

    public async Task<OverviewDto> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var metrics = await metricsReader.LoadAsync(now, cancellationToken);
        var computed = ComputeAll(catalog, metrics, now);
        var cityServices = computed.Where(c => !c.Service.Placeholder).ToList();

        var week = WeekStart(now);
        var current = KpiMath.Compute(week, week.AddDays(7), catalog.Incidents, catalog.FixPrs, catalog.Alerts);
        var previous = KpiMath.Compute(week.AddDays(-7), week, catalog.Incidents, catalog.FixPrs, catalog.Alerts);

        var active = catalog.OpenIncidents
            .OrderByDescending(i => i.Severity)
            .ThenByDescending(i => i.CreatedAt)
            .Take(ActiveIncidentLimit)
            .Select(i => ToIncident(i, catalog.FixPrs))
            .ToList();

        return new OverviewDto(
            GeneratedAt: now,
            CityStatus: ServiceHealth.Worst(cityServices.Select(c => c.Status)),
            ServiceCounts: new ServiceCountsDto(
                cityServices.Count,
                cityServices.Count(c => c.Status == ServiceHealth.Ok),
                cityServices.Count(c => c.Status == ServiceHealth.Warn),
                cityServices.Count(c => c.Status == ServiceHealth.Bad)),
            UpCounts: new UpCountsDto(
                cityServices.Count(c => c.Up.State == UpStates.Up),
                cityServices.Count(c => c.Up.State == UpStates.Partial),
                cityServices.Count(c => c.Up.State == UpStates.Down)),
            OpenIncidents: catalog.OpenIncidents.Count(),
            Teams: BuildTeams(catalog, computed),
            ActiveIncidents: active,
            Kpis: new HeadlineKpisDto(
                new KpiValueDto(current.AlertToIncidentRatio, previous.AlertToIncidentRatio, "ratio"),
                new KpiValueDto(current.MttrMinutes, previous.MttrMinutes, "minutes"),
                new KpiValueDto(current.TimeToDetectMinutes, previous.TimeToDetectMinutes, "minutes"),
                new KpiValueDto(current.AiResponseSeconds, previous.AiResponseSeconds, "seconds")),
            Local: await GetLocalProofAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<ServiceOverviewDto>> ListServicesAsync(
        string? team, ServiceStatusFilter? status, bool? synthetic, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var metrics = await metricsReader.LoadAsync(now, cancellationToken);
        var computed = ComputeAll(catalog, metrics, now);
        var byId = computed.ToDictionary(c => c.Service.Id, StringComparer.Ordinal);
        var teamNames = TeamNames(catalog);

        return computed
            .Where(c => team is null || string.Equals(c.Service.TeamId, team, StringComparison.Ordinal))
            .Where(c => status is null || c.Status == status.Value.Wire())
            .Where(c => synthetic is null || c.Service.Synthetic == synthetic.Value)
            .Select(c => ToOverview(c, byId, teamNames))
            .ToList();
    }

    public async Task<ServiceDetailDto?> GetServiceAsync(string id, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var metrics = await metricsReader.LoadAsync(now, cancellationToken);
        var computed = ComputeAll(catalog, metrics, now);
        var byId = computed.ToDictionary(c => c.Service.Id, StringComparer.Ordinal);
        if (!byId.TryGetValue(id, out var target))
        {
            return null;
        }

        var teamNames = TeamNames(catalog);
        var overview = ToOverview(target, byId, teamNames);
        var since = now.AddDays(-RecentDays);
        var incidents = catalog.Incidents
            .Where(i => OpsCatalog.Touches(i, id))
            .Where(i => i.Status != IncidentStatus.Resolved || (i.ResolvedAt ?? DateTimeOffset.MinValue) >= since)
            .ToList();
        var incidentIds = incidents.Select(i => i.Id).ToHashSet();
        var incidentsById = catalog.Incidents.ToDictionary(i => i.Id);
        var fixPrs = catalog.FixPrs
            .Where(f => string.Equals(f.Service, id, StringComparison.Ordinal) || incidentIds.Contains(f.IncidentId))
            .Take(20)
            .Select(f => ToFixPr(f, incidentsById))
            .ToList();

        return new ServiceDetailDto(
            overview.Id, overview.DisplayName, overview.Team, overview.TeamDisplayName, overview.Namespace,
            overview.ServiceType, overview.Language, overview.Runtime, overview.Synthetic, overview.Status,
            overview.Up, overview.Availability, overview.ErrorRate, overview.LatencyP95, overview.OpenIncidents,
            overview.MttrMinutes, overview.UsersAffected, overview.Uses, overview.UsedBy, overview.ExternalDependencies,
            incidents.OrderByDescending(i => i.CreatedAt).Select(i => ToIncident(i, catalog.FixPrs)).ToList(),
            fixPrs);
    }

    public async Task<TopologyDto> GetTopologyAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var metrics = await metricsReader.LoadAsync(now, cancellationToken);
        var computed = ComputeAll(catalog, metrics, now);
        var ids = computed.Select(c => c.Service.Id).ToHashSet(StringComparer.Ordinal);

        var nodes = computed
            .Select(c => new TopologyNodeDto(
                c.Service.Id, c.Service.DisplayName, c.Service.TeamId, c.Service.ServiceType.ToString().ToLowerInvariant(), c.Status))
            .ToList();
        var edges = computed
            .SelectMany(c => c.Service.DependsOn
                .Where(ids.Contains)
                .Select(dependency => new TopologyEdgeDto(c.Service.Id, dependency)))
            .ToList();

        return new TopologyDto(nodes, edges);
    }

    /// <summary>
    /// The known locations as GeoJSON. There is no per-location signal, so a location carries the status of its service.
    /// Locations of a service that is not in the catalog are left out.
    /// </summary>
    public async Task<MapFeatureCollectionDto> GetMapFeaturesAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var metrics = await metricsReader.LoadAsync(now, cancellationToken);
        var byId = ComputeAll(catalog, metrics, now).ToDictionary(c => c.Service.Id, StringComparer.Ordinal);
        var incidentIds = byId.Keys.ToDictionary(
            id => id,
            id => (IReadOnlyList<Guid>)catalog.OpenIncidents.Where(i => OpsCatalog.Touches(i, id)).Select(i => i.Id).ToList(),
            StringComparer.Ordinal);

        var features = MapLocations.All
            .Where(l => byId.ContainsKey(l.ServiceId))
            .Select(l =>
            {
                var status = byId[l.ServiceId].Status;
                return new MapFeatureDto(
                    "Feature",
                    l.Id,
                    new MapPointDto("Point", [l.Longitude, l.Latitude]),
                    new MapFeaturePropertiesDto(
                        l.ServiceId, l.Kind, l.Name, status,
                        status == ServiceHealth.Ok ? [] : incidentIds[l.ServiceId],
                        l.Detail));
            })
            .ToList();

        return new MapFeatureCollectionDto("FeatureCollection", features);
    }

    public async Task<IReadOnlyList<TeamDto>> ListTeamsAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var metrics = await metricsReader.LoadAsync(now, cancellationToken);
        return BuildTeams(catalog, ComputeAll(catalog, metrics, now));
    }

    public async Task<IReadOnlyList<AgentStatusDto>> ListAgentsAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);

        return AgentCatalog.All.Select(entry =>
        {
            var runs = catalog.AgentRuns
                .Where(r => string.Equals(r.Agent, entry.Id, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.StartedAt)
                .ToList();
            if (runs.Count == 0)
            {
                return new AgentStatusDto(entry.Id, entry.DisplayName, entry.Kind, "offline", null, null, 0, null, null);
            }

            var latest = runs[0];
            var state = latest.Outcome == AgentOutcome.Failure
                ? "error"
                : latest.StartedAt.AddMilliseconds(latest.DurationMs) > now ? "running" : "idle";
            var successes = runs.Count(r => r.Outcome == AgentOutcome.Success);

            return new AgentStatusDto(
                entry.Id,
                entry.DisplayName,
                entry.Kind,
                state,
                null,
                latest.StartedAt,
                runs.Count,
                (double)successes / runs.Count,
                (int)Math.Round(runs.Average(r => (double)r.DurationMs), MidpointRounding.AwayFromZero));
        }).ToList();
    }

    /// <summary>
    /// Deterministic Turkish sentences from the same data as the rest of the surface (generatedBy "rules").
    /// Order: open critical and warning incidents, bad services without an incident, this week's alarms, AI closures,
    /// the metric source state, and an all-clear when nothing else was said.
    /// </summary>
    public async Task<ExecutiveSummaryDto> GetSummaryAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var metrics = await metricsReader.LoadAsync(now, cancellationToken);
        var computed = ComputeAll(catalog, metrics, now);
        var items = new List<SummaryItemDto>();

        var open = catalog.OpenIncidents.OrderByDescending(i => i.CreatedAt).ToList();
        foreach (var incident in open.Where(i => i.Severity == Severity.Critical).Take(3))
        {
            items.Add(new SummaryItemDto(
                $"incident-{incident.Id:N}", ServiceHealth.Bad,
                $"{DisplayId(incident.Number)} açık: {incident.Title} (kritik), {incident.Links.Count} alarm bağlı.",
                incident.Id, incident.Services.FirstOrDefault()));
        }

        foreach (var incident in open.Where(i => i.Severity == Severity.Warning).Take(2))
        {
            items.Add(new SummaryItemDto(
                $"incident-{incident.Id:N}", ServiceHealth.Warn,
                $"{DisplayId(incident.Number)} izleniyor: {incident.Title}.",
                incident.Id, incident.Services.FirstOrDefault()));
        }

        var incidentServices = open.SelectMany(i => i.Services).ToHashSet(StringComparer.Ordinal);
        foreach (var service in computed.Where(c => c.Status == ServiceHealth.Bad && !incidentServices.Contains(c.Service.Id)).Take(3))
        {
            var error = service.ErrorNow is { } e ? $" Hata oranı %{TrNumber.OneDecimal(e)}." : string.Empty;
            items.Add(new SummaryItemDto(
                $"service-{service.Service.Id}", ServiceHealth.Bad,
                $"{service.Service.DisplayName} sağlıksız görünüyor.{error}",
                null, service.Service.Id));
        }

        var week = WeekStart(now);
        var alarms = AlarmCounts(catalog, week, week.AddDays(7));
        var weekKpis = KpiMath.Compute(week, week.AddDays(7), catalog.Incidents, catalog.FixPrs, catalog.Alerts);
        items.Add(alarms.Alerts == 0
            ? new SummaryItemDto("alarms-week", "info", "Bu hafta alarm gelmedi.", null, null)
            : new SummaryItemDto(
                "alarms-week", ServiceHealth.Ok,
                $"Bu hafta {TrNumber.Int(alarms.Alerts)} alarm {TrNumber.Int(alarms.Incidents)} olayda toplandı.",
                null, null));

        items.Add(weekKpis.ClosedByAi == 0
            ? new SummaryItemDto("ai-closed", "info", "Bu hafta yapay zeka önerisiyle kapanan olay yok.", null, null)
            : new SummaryItemDto(
                "ai-closed", ServiceHealth.Ok,
                $"Bu hafta {TrNumber.Int(weekKpis.ClosedByAi)} olay yapay zeka önerisiyle kapandı.",
                null, null));

        if (!metrics.Available)
        {
            items.Add(new SummaryItemDto(
                "metrics-unavailable", ServiceHealth.Warn,
                "Metrik kaynağına (Prometheus) şu an ulaşılamıyor; servis sağlık sinyalleri güncel değil.",
                null, null));
        }
        else if (items.All(i => i.Tone is "info" or ServiceHealth.Ok))
        {
            items.Add(new SummaryItemDto("all-clear", ServiceHealth.Ok, "Şehirde açık olay yok; izlenen servisler normal.", null, null));
        }

        return new ExecutiveSummaryDto(now, "rules", items);
    }

    // ---- shared computation ----

    /// <summary>Every service with its status, up state, availability, series and incident figures.</summary>
    internal static IReadOnlyList<ServiceComputed> ComputeAll(OpsCatalog catalog, ServiceMetrics metrics, DateTimeOffset now)
    {
        var resolvedSince = now.AddDays(-RecentDays);
        var result = new List<ServiceComputed>();

        foreach (var service in catalog.Services)
        {
            var open = catalog.OpenIncidents.Where(i => OpsCatalog.Touches(i, service.Id)).ToList();
            var seen = metrics.Available && metrics.LastSeenUnix.ContainsKey(service.Id);
            var monitored = seen && !service.Placeholder;
            var instancesUp = metrics.InstancesUp.GetValueOrDefault(service.Id);
            var instancesTotal = metrics.InstancesTotal.GetValueOrDefault(service.Id);

            var upState = seen ? UpStateFor(instancesUp, instancesTotal) : UpStates.Down;
            var lastCheck = seen
                ? DateTimeOffset.FromUnixTimeSeconds((long)metrics.LastSeenUnix[service.Id])
                : now;
            var up = new UpInfoDto(
                upState,
                lastCheck,
                seen ? instancesUp : null,
                seen ? instancesTotal : null);

            double? errorForFold = metrics.Available && metrics.ErrorPercentNow.TryGetValue(service.Id, out var e) ? e : null;
            double? latencyForFold = metrics.Available && metrics.LatencyP95MsNow.TryGetValue(service.Id, out var l) ? l : null;
            var status = ServiceHealth.Fold(
                open.Select(i => i.Severity),
                monitored ? upState : null,
                errorForFold,
                latencyForFold);

            var daily = metrics.AvailabilityDaily.TryGetValue(service.Id, out var days) ? days : Array.Empty<DailyPointDto>();
            var availability = new AvailabilityDto(
                daily.Count == 0 ? 0 : Round(daily.Average(d => d.Value)),
                daily);

            var resolvedRecent = catalog.Incidents
                .Where(i => i.ResolvedAt is { } r && r >= resolvedSince && OpsCatalog.Touches(i, service.Id))
                .ToList();
            var mttr = resolvedRecent.Count == 0
                ? (double?)null
                : Round(resolvedRecent.Average(i => (i.ResolvedAt!.Value - i.CreatedAt).TotalMinutes));

            result.Add(new ServiceComputed(
                service,
                status,
                up,
                monitored,
                errorForFold,
                latencyForFold,
                open.Count,
                mttr,
                open.Count > 0 && metrics.Available ? (int)Math.Round(metrics.Failed1h.GetValueOrDefault(service.Id)) : 0,
                availability,
                new HourlySeriesDto(
                    errorForFold ?? 0,
                    "percent",
                    metrics.ErrorPercentHourly.TryGetValue(service.Id, out var eh) ? eh : Array.Empty<SeriesPointDto>()),
                new HourlySeriesDto(
                    latencyForFold ?? 0,
                    "ms",
                    metrics.LatencyP95Hourly.TryGetValue(service.Id, out var lh) ? lh : Array.Empty<SeriesPointDto>())));
        }

        return result;
    }

    /// <summary>Up state from instance counts. Follows contracts/otel-conventions.md: all instances up, some, none.</summary>
    internal static string UpStateFor(int instancesUp, int instancesTotal)
    {
        if (instancesUp <= 0)
        {
            return UpStates.Down;
        }
        return instancesUp < instancesTotal ? UpStates.Partial : UpStates.Up;
    }

    internal static DateTimeOffset WeekStart(DateTimeOffset now)
    {
        var day = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
        var sinceMonday = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-sinceMonday);
    }

    internal static (int Alerts, int Incidents) AlarmCounts(OpsCatalog catalog, DateTimeOffset from, DateTimeOffset to) => (
        catalog.Alerts.Count(a => a.StartsAt >= from && a.StartsAt < to),
        catalog.Incidents.Count(i => i.CreatedAt >= from && i.CreatedAt < to));

    internal static string DisplayId(int number) => $"INC-{number:0000}";

    public async Task<LocalProofDto> GetLocalProofAsync(CancellationToken cancellationToken)
    {
        var external = await prometheus.InstantAsync(PromQueries.LlmExternalCalls("30d"), cancellationToken);
        if (external is null)
        {
            // Metrics unreachable: the gateway has no external route by design (netpol), so report the design value.
            return new LocalProofDto(1, 0);
        }

        var externalCalls = (int)Math.Round(external.Sum(s => s.Value));
        if (externalCalls == 0)
        {
            return new LocalProofDto(1, 0);
        }

        var requests = await prometheus.InstantAsync(PromQueries.LlmRequests("30d"), cancellationToken) ?? Array.Empty<PromSample>();
        var total = requests.Sum(s => s.Value);
        return new LocalProofDto(total > 0 ? Math.Max(0, 1 - externalCalls / total) : 0, externalCalls);
    }

    private static IReadOnlyList<TeamDto> BuildTeams(OpsCatalog catalog, IReadOnlyList<ServiceComputed> computed) =>
        catalog.Teams.Select(team =>
        {
            var mine = computed.Where(c => c.Service.TeamId == team.Id).ToList();
            return new TeamDto(
                team.Id,
                team.DisplayName,
                ServiceHealth.Worst(mine.Select(c => c.Status)),
                mine.Select(c => c.Service.Id).ToList(),
                catalog.OpenIncidents.Count(i => i.Team == team.Id));
        }).ToList();

    private static ServiceOverviewDto ToOverview(
        ServiceComputed c,
        IReadOnlyDictionary<string, ServiceComputed> byId,
        IReadOnlyDictionary<string, string> teamNames)
    {
        var service = c.Service;
        var uses = service.DependsOn
            .Where(byId.ContainsKey)
            .Select(d => Ref(byId[d]))
            .ToList();
        var usedBy = byId.Values
            .Where(o => o.Service.DependsOn.Contains(service.Id, StringComparer.Ordinal))
            .Select(Ref)
            .ToList();

        return new ServiceOverviewDto(
            service.Id,
            service.DisplayName,
            service.TeamId,
            teamNames.GetValueOrDefault(service.TeamId),
            service.Namespace,
            service.ServiceType.ToString().ToLowerInvariant(),
            service.Language,
            service.Runtime,
            service.Synthetic,
            c.Status,
            c.Up,
            c.Availability,
            c.ErrorRate,
            c.LatencyP95,
            c.OpenIncidents,
            c.MttrMinutes,
            c.UsersAffected,
            uses,
            usedBy,
            service.ExternalDependencies);
    }

    private static ServiceRefDto Ref(ServiceComputed c) => new(c.Service.Id, c.Service.DisplayName, c.Status);

    private static IReadOnlyDictionary<string, string> TeamNames(OpsCatalog catalog) =>
        catalog.Teams.ToDictionary(t => t.Id, t => t.DisplayName, StringComparer.Ordinal);

    internal static OpsIncidentSummaryDto ToIncident(Incident incident, IReadOnlyList<FixPr> fixPrs)
    {
        var latest = incident.Analyses.OrderByDescending(a => a.CreatedAt).FirstOrDefault();
        var lastPr = fixPrs
            .Where(f => f.IncidentId == incident.Id)
            .OrderByDescending(f => f.CreatedAt)
            .FirstOrDefault();

        return new OpsIncidentSummaryDto(
            incident.Id,
            incident.Number,
            DisplayId(incident.Number),
            incident.Status,
            incident.Title,
            incident.Team,
            incident.Services,
            incident.Severity,
            incident.CreatedAt,
            incident.UpdatedAt,
            incident.ResolvedAt,
            latest is null
                ? null
                : new AnalysisViewDto(
                    latest.Id, latest.Hypothesis, latest.PlainSummaryTr, latest.Confidence,
                    latest.NeedsReview, latest.Model, latest.CreatedAt),
            incident.Links.Count,
            lastPr is null ? null : FixPrStates.From(lastPr.Status));
    }

    private static FixPrDto ToFixPr(FixPr fixPr, IReadOnlyDictionary<Guid, Incident> incidents)
    {
        var incident = incidents.GetValueOrDefault(fixPr.IncidentId);
        return new FixPrDto(
            fixPr.Id,
            fixPr.Number,
            fixPr.Title ?? fixPr.ChangeSummary,
            fixPr.Repo,
            fixPr.Branch,
            fixPr.Kind == FixPrKind.ImageRevert ? "image_revert" : "config_change",
            fixPr.Service ?? incident?.Services.FirstOrDefault() ?? string.Empty,
            incident?.Team ?? string.Empty,
            fixPr.IncidentId,
            incident?.Number ?? 0,
            FixPrStates.From(fixPr.Status),
            fixPr.Url,
            fixPr.ChangeSummary,
            fixPr.CreatedAt,
            fixPr.Status == FixPrStatus.Merged ? fixPr.UpdatedAt : null,
            fixPr.Status == FixPrStatus.Closed ? fixPr.UpdatedAt : null);
    }

    private static double Round(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

/// <summary>A service with everything the dashboard derives for it.</summary>
internal sealed record ServiceComputed(
    Service Service,
    string Status,
    UpInfoDto Up,
    bool Monitored,
    double? ErrorNow,
    double? LatencyNow,
    int OpenIncidents,
    double? MttrMinutes,
    int UsersAffected,
    AvailabilityDto Availability,
    HourlySeriesDto ErrorRate,
    HourlySeriesDto LatencyP95);

/// <summary>Query filter for ?status= on /bff/services (contract ServiceStatus).</summary>
public enum ServiceStatusFilter
{
    Ok,
    Warn,
    Bad,
}

public static class ServiceStatusFilterExtensions
{
    public static string Wire(this ServiceStatusFilter filter) => filter switch
    {
        ServiceStatusFilter.Warn => ServiceHealth.Warn,
        ServiceStatusFilter.Bad => ServiceHealth.Bad,
        _ => ServiceHealth.Ok,
    };
}
