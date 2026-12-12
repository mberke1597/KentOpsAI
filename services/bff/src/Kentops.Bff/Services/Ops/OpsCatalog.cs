using System.Globalization;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Services.Prometheus;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services.Ops;

/// <summary>
/// Database rows the read surface works on, loaded once per request. Demo scale: the lists are small, so filtering
/// happens in memory (the JSON columns cannot be queried by EF InMemory and Postgres alike).
/// </summary>
public sealed record OpsCatalog(
    IReadOnlyList<Team> Teams,
    IReadOnlyList<Service> Services,
    IReadOnlyList<Incident> Incidents,
    IReadOnlyList<FixPr> FixPrs,
    IReadOnlyList<Alert> Alerts,
    IReadOnlyList<AgentRun> AgentRuns)
{
    /// <summary>Incidents not yet resolved (open, analyzing, mitigating).</summary>
    public IEnumerable<Incident> OpenIncidents => Incidents.Where(i => i.Status != IncidentStatus.Resolved);

    public static bool Touches(Incident incident, string serviceId) => incident.Services.Contains(serviceId, StringComparer.Ordinal);
}

/// <summary>Reads the catalog from the database.</summary>
public sealed class OpsCatalogReader(KentOpsDbContext db)
{
    /// <summary>Alerts older than this many days are not needed by any window (26 weeks plus the current one).</summary>
    public const int AlertHistoryDays = 27 * 7;

    public async Task<OpsCatalog> LoadAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var teams = await db.Teams.AsNoTracking().OrderBy(t => t.Id).ToListAsync(cancellationToken);
        var services = await db.Services.AsNoTracking().OrderBy(s => s.Id).ToListAsync(cancellationToken);
        var incidents = await db.Incidents.AsNoTracking()
            .Include(i => i.Links).ThenInclude(l => l.Alert)
            .Include(i => i.Analyses)
            .OrderByDescending(i => i.CreatedAt)
            .ToListAsync(cancellationToken);
        var fixPrs = await db.FixPrs.AsNoTracking().OrderByDescending(f => f.CreatedAt).ToListAsync(cancellationToken);
        var since = now.AddDays(-AlertHistoryDays);
        var alerts = await db.Alerts.AsNoTracking().Where(a => a.StartsAt >= since).ToListAsync(cancellationToken);
        var runs = await db.AgentRuns.AsNoTracking().ToListAsync(cancellationToken);

        return new OpsCatalog(teams, services, incidents, fixPrs, alerts, runs);
    }
}

/// <summary>
/// Per-service signals from Prometheus. <see cref="Available"/> is false when any instant query failed; then every
/// metric field stays empty and the status is folded from incidents only.
/// </summary>
public sealed record ServiceMetrics(
    bool Available,
    IReadOnlyDictionary<string, double> ErrorPercentNow,
    IReadOnlyDictionary<string, double> LatencyP95MsNow,
    IReadOnlyDictionary<string, long> LastSeenUnix,
    IReadOnlySet<string> SeenLastDay,
    IReadOnlyDictionary<string, int> InstancesUp,
    IReadOnlyDictionary<string, int> InstancesTotal,
    IReadOnlyDictionary<string, double> Failed1h,
    IReadOnlyDictionary<string, IReadOnlyList<SeriesPointDto>> ErrorPercentHourly,
    IReadOnlyDictionary<string, IReadOnlyList<SeriesPointDto>> LatencyP95Hourly,
    IReadOnlyDictionary<string, IReadOnlyList<DailyPointDto>> AvailabilityDaily)
{
    public static ServiceMetrics Unavailable { get; } = new(
        false,
        Empty<double>(), Empty<double>(), Empty<long>(), new HashSet<string>(),
        Empty<int>(), Empty<int>(), Empty<double>(),
        Empty<IReadOnlyList<SeriesPointDto>>(), Empty<IReadOnlyList<SeriesPointDto>>(), Empty<IReadOnlyList<DailyPointDto>>());

    private static IReadOnlyDictionary<string, T> Empty<T>() => new Dictionary<string, T>();
}

/// <summary>Loads <see cref="ServiceMetrics"/> with the PromQL of contracts/otel-conventions.md (v1).</summary>
public sealed class ServiceMetricsReader(IPrometheusClient prometheus)
{
    /// <summary>Hourly series cover the last 24 hours; availability covers the last 30 whole UTC days.</summary>
    public async Task<ServiceMetrics> LoadAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var hourEnd = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        var hourStart = hourEnd.AddHours(-23);
        // Daily points are 24-hour windows ending at the point. The last window ends at the current hour, so a service with
        // only a few hours of data already has a value; days without data stay out of the series (no zero fill).
        var dayEnd = hourEnd;
        var dayStart = dayEnd.AddDays(-29);

        var errorNow = prometheus.InstantAsync(PromQueries.ErrorRatePercent, cancellationToken);
        var latencyNow = prometheus.InstantAsync(PromQueries.LatencyP95Ms, cancellationToken);
        var lastSeen = prometheus.InstantAsync(PromQueries.LastSeen, cancellationToken);
        var instancesTotal = prometheus.InstantAsync(PromQueries.InstancesTotal, cancellationToken);
        var instancesUp = prometheus.InstantAsync(PromQueries.InstancesUp, cancellationToken);
        var seenLastDay = prometheus.InstantAsync(PromQueries.SeenLastDay, cancellationToken);
        var failed = prometheus.InstantAsync(PromQueries.Failed1h, cancellationToken);
        var errorHourly = prometheus.RangeAsync(PromQueries.ErrorRatePercent, hourStart, hourEnd, TimeSpan.FromHours(1), cancellationToken);
        var latencyHourly = prometheus.RangeAsync(PromQueries.LatencyP95Ms, hourStart, hourEnd, TimeSpan.FromHours(1), cancellationToken);
        var availability = prometheus.RangeAsync(PromQueries.AvailabilityPercentDaily, dayStart, dayEnd, TimeSpan.FromDays(1), cancellationToken);

        await Task.WhenAll(errorNow, latencyNow, lastSeen, seenLastDay, instancesTotal, instancesUp, failed, errorHourly, latencyHourly, availability);

        var instants = new[] { errorNow.Result, latencyNow.Result, lastSeen.Result, seenLastDay.Result, instancesTotal.Result, instancesUp.Result, failed.Result };
        if (instants.Any(r => r is null))
        {
            return ServiceMetrics.Unavailable;
        }

        return new ServiceMetrics(
            Available: true,
            ErrorPercentNow: Values(errorNow.Result!),
            LatencyP95MsNow: Values(latencyNow.Result!),
            LastSeenUnix: Values(lastSeen.Result!, s => (long)Math.Round(s.Value)),
            SeenLastDay: Values(seenLastDay.Result!).Keys.ToHashSet(StringComparer.Ordinal),
            InstancesUp: Values(instancesUp.Result!, s => (int)Math.Round(s.Value)),
            InstancesTotal: Values(instancesTotal.Result!, s => (int)Math.Round(s.Value)),
            Failed1h: Values(failed.Result!),
            ErrorPercentHourly: Hourly(errorHourly.Result),
            LatencyP95Hourly: Hourly(latencyHourly.Result),
            AvailabilityDaily: Daily(availability.Result));
    }

    /// <summary>Last value per service. Samples without a service_name label are ignored.</summary>
    private static IReadOnlyDictionary<string, double> Values(IEnumerable<PromSample> samples) =>
        Values(samples, s => s.Value);

    private static IReadOnlyDictionary<string, T> Values<T>(IEnumerable<PromSample> samples, Func<PromSample, T> pick)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var sample in samples)
        {
            if (sample.Label("service_name") is { } service)
            {
                result[service] = pick(sample);
            }
        }
        return result;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<SeriesPointDto>> Hourly(IReadOnlyList<PromSeries>? series)
    {
        var result = new Dictionary<string, IReadOnlyList<SeriesPointDto>>(StringComparer.Ordinal);
        foreach (var s in series ?? Array.Empty<PromSeries>())
        {
            if (s.Label("service_name") is { } service)
            {
                result[service] = s.Points.Select(p => new SeriesPointDto(p.Ts, Round(p.Value))).ToList();
            }
        }
        return result;
    }

    /// <summary>A daily point at ts describes the UTC day before ts (the query window closes at ts).</summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<DailyPointDto>> Daily(IReadOnlyList<PromSeries>? series)
    {
        var result = new Dictionary<string, IReadOnlyList<DailyPointDto>>(StringComparer.Ordinal);
        foreach (var s in series ?? Array.Empty<PromSeries>())
        {
            if (s.Label("service_name") is { } service)
            {
                result[service] = s.Points
                    .Select(p => new DailyPointDto(DateOnly.FromDateTime(p.Ts.UtcDateTime.AddDays(-1)), Round(p.Value)))
                    .ToList();
            }
        }
        return result;
    }

    private static double Round(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

/// <summary>Turkish number formatting for generated sentences, without culture dependence.</summary>
public static class TrNumber
{
    public static string Int(double value) =>
        Math.Round(value, 0, MidpointRounding.AwayFromZero).ToString("#,0", CultureInfo.InvariantCulture).Replace(',', '.');

    public static string OneDecimal(double value) =>
        value.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');
}
