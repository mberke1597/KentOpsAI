using Microsoft.Extensions.Options;
using Kentops.Bff.Services.Prometheus;

namespace Kentops.Bff.Services.Ops;

/// <summary>
/// Statistics of the executive dashboard: weekly KPIs, alarm statistics, AI usage and cost (notional), and the KPI
/// values the snapshot worker publishes. Weeks start on Monday, UTC.
/// </summary>
public sealed class OpsStatsService(
    OpsCatalogReader catalogReader,
    IPrometheusClient prometheus,
    IOptions<AiUsageOptions> aiOptions,
    IGatewayModels gatewayModels,
    TimeProvider clock)
{
    public async Task<KpisDto> GetKpisAsync(int weeks, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var week = OpsReadService.WeekStart(now);

        var result = new List<WeeklyKpiDto>();
        for (var back = weeks - 1; back >= 0; back--)
        {
            var start = week.AddDays(-7 * back);
            var kpi = KpiMath.Compute(start, start.AddDays(7), catalog.Incidents, catalog.FixPrs, catalog.Alerts);
            result.Add(new WeeklyKpiDto(
                DateOnly.FromDateTime(start.UtcDateTime),
                kpi.MttrMinutes,
                kpi.TimeToDetectMinutes,
                kpi.IncidentCount,
                kpi.AiResponseSeconds));
        }

        return new KpisDto(result);
    }

    public async Task<AlarmStatsDto> GetAlarmStatsAsync(int weeks, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var week = OpsReadService.WeekStart(now);

        var series = new List<AlarmWeekDto>();
        for (var back = weeks - 1; back >= 0; back--)
        {
            var start = week.AddDays(-7 * back);
            var end = start.AddDays(7);
            series.Add(new AlarmWeekDto(
                DateOnly.FromDateTime(start.UtcDateTime),
                catalog.Alerts.Count(a => a.StartsAt >= start && a.StartsAt < end),
                catalog.Alerts.Count(a => a.EndsAt is { } e && e >= start && e < end)));
        }

        var current = KpiMath.Compute(week, week.AddDays(7), catalog.Incidents, catalog.FixPrs, catalog.Alerts);
        var (alerts, incidents) = OpsReadService.AlarmCounts(catalog, week, week.AddDays(7));

        return new AlarmStatsDto(
            ThisWeek: new AlarmThisWeekDto(
                current.IncidentCount,
                current.ClosedByAi,
                current.ClosedByTeam,
                catalog.OpenIncidents.Count()),
            Weeks: series,
            Reduction: new AlarmReductionDto(alerts, incidents, incidents == 0 ? null : (double)alerts / incidents));
    }

    /// <summary>
    /// AI usage over a range, from the model gateway counters. Cost is notional: GPU seconds x TryPerGpuSecond, labelled
    /// "tahmini". The budget is the prorated share of BudgetGpuSecondsPerMonth. When Prometheus is unreachable the usage
    /// values are zero (see README).
    /// </summary>
    public async Task<AiUsageDto> GetAiUsageAsync(string range, CancellationToken cancellationToken)
    {
        var options = aiOptions.Value;
        var days = AiCost.WindowDays(range) ?? throw new ArgumentOutOfRangeException(nameof(range));
        var window = AiCost.WindowLength(days);
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);

        var requests = prometheus.InstantAsync(PromQueries.LlmRequests(window), cancellationToken);
        var tokens = prometheus.InstantAsync(PromQueries.LlmTokens(window), cancellationToken);
        var gpu = prometheus.InstantAsync(PromQueries.LlmGpuSeconds(window), cancellationToken);
        var pii = prometheus.InstantAsync(PromQueries.LlmPiiMasked(window), cancellationToken);
        var external = prometheus.InstantAsync(PromQueries.LlmExternalCalls(window), cancellationToken);
        var hourly = prometheus.RangeAsync(
            PromQueries.LlmTokensStep(days == 1 ? "1h" : "1d"),
            days == 1 ? now.AddHours(-23) : now.AddDays(-(days - 1)),
            now,
            days == 1 ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1),
            cancellationToken);

        var served = gatewayModels.ListAsync(cancellationToken);

        await Task.WhenAll(requests, tokens, gpu, pii, external, hourly, served);
        var (chatModel, embeddingModel) = AiModelResolver.Resolve(options, served.Result);

        var requestRows = requests.Result ?? Array.Empty<PromSample>();
        var tokenRows = tokens.Result ?? Array.Empty<PromSample>();
        var gpuRows = gpu.Result ?? Array.Empty<PromSample>();

        var promptTokens = Sum(tokenRows, "prompt");
        var completionTokens = Sum(tokenRows, "completion");
        var gpuSeconds = gpuRows.Sum(s => s.Value);
        var estimate = AiCost.Estimate(gpuSeconds, options.TryPerGpuSecond);
        var limit = AiCost.BudgetLimit(options.BudgetGpuSecondsPerMonth, days);
        var incidents = catalog.Incidents.Count(i => i.CreatedAt >= now.AddDays(-days) && i.CreatedAt <= now);

        var byAgent = requestRows
            .Select(s => s.Label("agent") ?? "unknown")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(a => a, StringComparer.Ordinal)
            .Select(agent => new AiAgentUsageDto(
                agent,
                TokensOf(tokenRows, agent),
                gpuRows.Where(s => s.Label("agent") == agent).Sum(s => s.Value),
                requestRows.Where(s => s.Label("agent") == agent).Sum(s => s.Value)))
            .ToList();

        var hourlyPoints = hourly.Result is null
            ? Array.Empty<SeriesPointDto>()
            : hourly.Result.SelectMany(s => s.Points).Select(p => new SeriesPointDto(p.Ts, p.Value)).ToArray();

        return new AiUsageDto(
            Range: range,
            Model: new AiModelDto(chatModel, options.ModelProfile, embeddingModel, true),
            Tokens: new AiTokensDto(promptTokens, completionTokens, promptTokens + completionTokens),
            Requests: requestRows.Sum(s => s.Value),
            GpuSeconds: gpuSeconds,
            Cost: new AiCostDto(estimate, AiCost.Currency, AiCost.PerIncident(estimate, incidents), AiCost.Method),
            Budget: new AiBudgetDto(limit, Math.Round(AiCost.UsedPercent(gpuSeconds, limit), 2)),
            ByAgent: byAgent,
            Hourly: hourlyPoints,
            Local: new AiLocalDto(
                (int)Math.Round(external.Result is null ? 0 : external.Result.Sum(s => s.Value)),
                (int)Math.Round(pii.Result is null ? 0 : pii.Result.Sum(s => s.Value))));
    }

    /// <summary>Current-week KPI values for the snapshot worker and the gauges (city-wide).</summary>
    public async Task<KpiValues> GetCurrentWeekKpisAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var week = OpsReadService.WeekStart(now);
        return KpiMath.Compute(week, week.AddDays(7), catalog.Incidents, catalog.FixPrs, catalog.Alerts);
    }

    private static double Sum(IEnumerable<PromSample> rows, string direction) =>
        rows.Where(s => s.Label("direction") == direction).Sum(s => s.Value);

    private static double TokensOf(IEnumerable<PromSample> rows, string agent) =>
        rows.Where(s => s.Label("agent") == agent).Sum(s => s.Value);
}
