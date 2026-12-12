using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Domain.Model;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services.Ops;

/// <summary>
/// Publishes the current-week KPIs as gauges every 5 minutes and persists one kpi_snapshots row per KPI every hour
/// (city-wide, team null). Hosted only when Workers:Enabled is true (see OpsReadRegistration).
/// </summary>
public sealed class KpiSnapshotWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<KpiSnapshotWorker> logger) : BackgroundService
{
    public static readonly TimeSpan GaugeInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan SnapshotInterval = TimeSpan.FromHours(1);

    /// <summary>Metric used to find the time of the last snapshot. It is an int, so it is written on every run.</summary>
    private const string ReferenceMetric = "incident_count";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(GaugeInterval);
        try
        {
            do
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "KPI run failed; retrying in {Minutes} minutes.", GaugeInterval.TotalMinutes);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    /// <summary>One run: refresh the gauges, and write snapshots when the last ones are at least an hour old.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var stats = scope.ServiceProvider.GetRequiredService<OpsStatsService>();
        var reads = scope.ServiceProvider.GetRequiredService<OpsReadService>();
        var db = scope.ServiceProvider.GetRequiredService<KentOpsDbContext>();

        var kpi = await stats.GetCurrentWeekKpisAsync(cancellationToken);
        var local = await reads.GetLocalProofAsync(cancellationToken);
        KpiGauges.Publish(kpi, local.LocalModelRatio);

        var now = clock.GetUtcNow();
        var lastSnapshot = await db.KpiSnapshots.AsNoTracking()
            .Where(k => k.Metric == ReferenceMetric && k.Team == null)
            .OrderByDescending(k => k.Ts)
            .Select(k => (DateTimeOffset?)k.Ts)
            .FirstOrDefaultAsync(cancellationToken);
        if (lastSnapshot is not null && now - lastSnapshot.Value < SnapshotInterval)
        {
            return;
        }

        foreach (var (metric, value) in KpiGauges.Values(kpi, local.LocalModelRatio))
        {
            if (value is { } v)
            {
                db.KpiSnapshots.Add(new KpiSnapshot { Ts = now, Metric = metric, Team = null, Value = v });
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("KPI snapshot written at {Ts}.", now);
    }
}
