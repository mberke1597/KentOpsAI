using Kentops.Bff.Domain.Model;
using Kentops.Bff.Services.Ops;

namespace Kentops.Bff.Tests;

/// <summary>KPI arithmetic, notional AI cost and status folding. Pure functions, no I/O.</summary>
public sealed class OpsMathTests
{
    private static readonly DateTimeOffset From = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = From.AddDays(7);

    private static DateTimeOffset At(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static Incident Inc(int number, DateTimeOffset createdAt, DateTimeOffset? resolvedAt = null, DateTimeOffset? firstAction = null) => new()
    {
        Id = Guid.NewGuid(),
        Number = number,
        Title = "t",
        Team = "odeme",
        Services = ["odeme-api"],
        Severity = Severity.Critical,
        Status = resolvedAt is null ? IncidentStatus.Open : IncidentStatus.Resolved,
        CreatedAt = createdAt,
        UpdatedAt = resolvedAt ?? createdAt,
        ResolvedAt = resolvedAt,
        FirstOperatorActionAt = firstAction,
        DedupeKey = $"k-{number}",
    };

    private static FixPr Pr(Incident incident, FixPrStatus status, DateTimeOffset createdAt, DateTimeOffset updatedAt) => new()
    {
        Id = Guid.NewGuid(),
        IncidentId = incident.Id,
        Repo = "ibb/city-manifests",
        Number = Random.Shared.Next(1, 1_000_000),
        Url = "http://gitea.localhost/pr",
        Branch = "ai/fix",
        ChangeSummary = "tag",
        Kind = FixPrKind.ImageRevert,
        Status = status,
        CreatedAt = createdAt,
        UpdatedAt = updatedAt,
    };

    private static Alert Al(DateTimeOffset startsAt) => new()
    {
        Id = Guid.NewGuid(),
        Fingerprint = Guid.NewGuid().ToString("N"),
        Alertname = "A",
        Service = "odeme-api",
        Team = "odeme",
        Severity = Severity.Critical,
        StartsAt = startsAt,
        ReceivedAt = startsAt,
    };

    [Fact]
    public void Kpis_ComputeRatioMttrDetectReviewAndPr()
    {
        var i1 = Inc(1, At(8, 9, 0), resolvedAt: At(8, 10, 0));
        i1.Links.Add(new IncidentAlert { IncidentId = i1.Id, Alert = Al(At(8, 8, 55)) });
        i1.Analyses.Add(new Analysis { CreatedAt = At(8, 9, 1) });
        var i2 = Inc(2, At(9, 10, 0), resolvedAt: At(9, 12, 0), firstAction: At(9, 10, 10));
        i2.Links.Add(new IncidentAlert { IncidentId = i2.Id, Alert = Al(At(9, 9, 50)) });
        var i3 = Inc(3, At(10, 8, 0));
        i3.Links.Add(new IncidentAlert { IncidentId = i3.Id, Alert = Al(At(10, 7, 58)) });
        i3.Links.Add(new IncidentAlert { IncidentId = i3.Id, Alert = Al(At(10, 7, 59)) });

        var fixes = new[]
        {
            Pr(i2, FixPrStatus.Merged, At(9, 10, 5), At(9, 11, 0)),
            Pr(i3, FixPrStatus.Open, At(10, 8, 30), At(10, 8, 30)),
        };
        var alerts = new[] { Al(At(8, 8, 55)), Al(At(9, 9, 50)), Al(At(10, 7, 58)), Al(At(10, 7, 59)) };

        var kpi = KpiMath.Compute(From, To, new[] { i1, i2, i3 }, fixes, alerts);

        Assert.Equal(4, kpi.AlertCount);
        Assert.Equal(3, kpi.IncidentCount);
        Assert.Equal(2, kpi.ResolvedCount);
        Assert.Equal(4.0 / 3.0, kpi.AlertToIncidentRatio!.Value, 9);
        // Resolve time: i1 60 min, i2 120 min.
        Assert.Equal(90, kpi.MttrMinutes!.Value, 9);
        // Detection: i1 created 9:00, alert 8:55 (5 min); i2 10:00 vs 9:50 (10 min); i3 8:00 vs 7:58 (2 min).
        Assert.Equal((5.0 + 10.0 + 2.0) / 3.0, kpi.TimeToDetectMinutes!.Value, 9);
        // Only i1 has an analysis: 60 seconds.
        Assert.Equal(60, kpi.AiResponseSeconds!.Value, 9);
        // Review: only i2 has a first operator action at 10:10 (created 10:00).
        Assert.Equal(10, kpi.ReviewMinutes!.Value, 9);
        // Time to PR: i2 5 minutes, i3 30 minutes.
        Assert.Equal(17.5, kpi.TimeToPrMinutes!.Value, 9);
    }

    [Fact]
    public void ClosedByAi_NeedsMergedPrBeforeResolution()
    {
        var mergedThenResolved = Inc(10, At(8, 9, 0), resolvedAt: At(8, 11, 0));
        var mergedAfterResolved = Inc(11, At(8, 9, 0), resolvedAt: At(8, 10, 0));
        var openPr = Inc(12, At(8, 9, 0), resolvedAt: At(8, 10, 0));
        var fixes = new[]
        {
            Pr(mergedThenResolved, FixPrStatus.Merged, At(8, 9, 30), At(8, 10, 30)),
            Pr(mergedAfterResolved, FixPrStatus.Merged, At(8, 9, 30), At(8, 10, 30)),
            Pr(openPr, FixPrStatus.Open, At(8, 9, 30), At(8, 9, 30)),
        };
        var byIncident = fixes.GroupBy(f => f.IncidentId).ToDictionary(g => g.Key, g => g.ToList());

        Assert.True(KpiMath.ClosedByAi(mergedThenResolved, byIncident));
        Assert.False(KpiMath.ClosedByAi(mergedAfterResolved, byIncident));
        Assert.False(KpiMath.ClosedByAi(openPr, byIncident));

        var kpi = KpiMath.Compute(From, To, new[] { mergedThenResolved, mergedAfterResolved, openPr }, fixes, Array.Empty<Alert>());
        Assert.Equal(3, kpi.ResolvedCount);
        Assert.Equal(1, kpi.ClosedByAi);
        Assert.Equal(2, kpi.ClosedByTeam);
        Assert.Equal(1.0 / 3.0, kpi.ClosedByAiRatio!.Value, 9);
    }

    [Fact]
    public void Kpis_WithoutData_AreNullNotZero()
    {
        var kpi = KpiMath.Compute(From, To, Array.Empty<Incident>(), Array.Empty<FixPr>(), Array.Empty<Alert>());

        Assert.Null(kpi.AlertToIncidentRatio);
        Assert.Null(kpi.MttrMinutes);
        Assert.Null(kpi.TimeToDetectMinutes);
        Assert.Null(kpi.AiResponseSeconds);
        Assert.Null(kpi.ReviewMinutes);
        Assert.Null(kpi.TimeToPrMinutes);
        Assert.Null(kpi.ClosedByAiRatio);
        Assert.Equal(0, kpi.IncidentCount);
    }

    [Fact]
    public void Window_IsHalfOpen()
    {
        // Resolved exactly at the start of the next week belongs to the next week.
        var incident = Inc(20, At(6, 12, 0), resolvedAt: To);
        var kpi = KpiMath.Compute(From, To, new[] { incident }, Array.Empty<FixPr>(), Array.Empty<Alert>());
        Assert.Equal(0, kpi.ResolvedCount);
    }

    [Theory]
    [InlineData("24h", 1)]
    [InlineData("7d", 7)]
    [InlineData("30d", 30)]
    public void WindowDays_MapsKnownRanges(string range, int days) => Assert.Equal(days, AiCost.WindowDays(range));

    [Fact]
    public void WindowDays_RejectsUnknownRange() => Assert.Null(AiCost.WindowDays("5d"));

    [Fact]
    public void Cost_IsGpuSecondsTimesRate_RoundedToKurus()
    {
        // 640 GPU s x 0.0065 TRY = 4.16 TRY (notional).
        Assert.Equal(4.16, AiCost.Estimate(640, 0.0065));
        Assert.Equal(0, AiCost.Estimate(-5, 0.0065));
    }

    [Fact]
    public void Budget_IsProratedFromMonthlyLimit()
    {
        const double monthly = 108000;
        Assert.Equal(3600, AiCost.BudgetLimit(monthly, 1));
        Assert.Equal(25200, AiCost.BudgetLimit(monthly, 7));
        Assert.Equal(108000, AiCost.BudgetLimit(monthly, 30));
        Assert.Equal(17.78, Math.Round(AiCost.UsedPercent(640, AiCost.BudgetLimit(monthly, 1)), 2));
        Assert.Equal(0, AiCost.UsedPercent(640, 0));
    }

    [Fact]
    public void PerIncident_IsNullWithoutIncidents()
    {
        Assert.Null(AiCost.PerIncident(4.16, 0));
        Assert.Equal(2.08, AiCost.PerIncident(4.16, 2));
    }

    [Theory]
    [InlineData("info", null, null, null, ServiceHealth.Ok)]
    [InlineData("warning", null, null, null, ServiceHealth.Warn)]
    [InlineData("critical", null, null, null, ServiceHealth.Bad)]
    [InlineData("none", UpStates.Down, null, null, ServiceHealth.Bad)]
    [InlineData("none", UpStates.Partial, null, null, ServiceHealth.Warn)]
    [InlineData("none", null, 10.0, null, ServiceHealth.Bad)]
    [InlineData("none", null, 1.0, null, ServiceHealth.Warn)]
    [InlineData("none", null, 0.9, 1000.0, ServiceHealth.Warn)]
    [InlineData("none", UpStates.Up, 0.0, 12.0, ServiceHealth.Ok)]
    public void Status_FoldsIncidentsAndSignals(string severity, string? up, double? error, double? latency, string expected)
    {
        var severities = severity switch
        {
            "info" => new[] { Severity.Info },
            "warning" => new[] { Severity.Warning },
            "critical" => new[] { Severity.Critical },
            _ => Array.Empty<Severity>(),
        };
        Assert.Equal(expected, ServiceHealth.Fold(severities, up, error, latency));
    }

    [Fact]
    public void Worst_PicksBadOverWarnOverOk()
    {
        Assert.Equal(ServiceHealth.Bad, ServiceHealth.Worst(new[] { ServiceHealth.Ok, ServiceHealth.Bad, ServiceHealth.Warn }));
        Assert.Equal(ServiceHealth.Warn, ServiceHealth.Worst(new[] { ServiceHealth.Ok, ServiceHealth.Warn }));
        Assert.Equal(ServiceHealth.Ok, ServiceHealth.Worst(Array.Empty<string>()));
    }

    [Theory]
    [InlineData(3, 3, "up")]
    [InlineData(1, 3, "partial")]
    [InlineData(0, 2, "down")]
    public void UpState_FollowsInstanceCounts(int instancesUp, int instancesTotal, string expected) =>
        Assert.Equal(expected, OpsReadService.UpStateFor(instancesUp, instancesTotal));

    [Fact]
    public void WeekStart_IsMondayUtc()
    {
        // 2026-12-12 is a Saturday; its week starts on Monday 2026-12-07.
        Assert.Equal(From, OpsReadService.WeekStart(new DateTimeOffset(2026, 12, 12, 14, 33, 0, TimeSpan.Zero)));
        Assert.Equal(From, OpsReadService.WeekStart(new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.Zero)));
        Assert.Equal(From.AddDays(7), OpsReadService.WeekStart(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero)));
    }
}
