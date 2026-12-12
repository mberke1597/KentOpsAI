using Prometheus;

namespace Kentops.Bff.Services.Ops;

/// <summary>
/// City-wide KPIs of the current week as prometheus-net gauges on /metrics (kentops_bff_kpi_*). A KPI without data is
/// published as NaN, so a stale value never looks current.
/// </summary>
public static class KpiGauges
{
    private static readonly IReadOnlyDictionary<string, Gauge> Gauges = new Dictionary<string, Gauge>(StringComparer.Ordinal)
    {
        ["alert_to_incident_ratio"] = Metrics.CreateGauge("kentops_bff_kpi_alert_to_incident_ratio", "Alarm sayisi / olay sayisi (bu hafta)."),
        ["incident_count"] = Metrics.CreateGauge("kentops_bff_kpi_incident_count", "Bu hafta acilan olay sayisi."),
        ["mttr_minutes"] = Metrics.CreateGauge("kentops_bff_kpi_mttr_minutes", "Olay acilis ile cozulme arasi ortalama dakika (bu hafta cozulenler)."),
        ["time_to_detect_minutes"] = Metrics.CreateGauge("kentops_bff_kpi_time_to_detect_minutes", "Ilk alarm ile olay acilisi arasi ortalama dakika."),
        ["ai_response_seconds"] = Metrics.CreateGauge("kentops_bff_kpi_ai_response_seconds", "Olay acilisi ile ilk analiz arasi ortalama saniye."),
        ["review_minutes"] = Metrics.CreateGauge("kentops_bff_kpi_review_minutes", "Olay acilisi ile ilk operator aksiyonu arasi ortalama dakika."),
        ["time_to_pr_minutes"] = Metrics.CreateGauge("kentops_bff_kpi_time_to_pr_minutes", "Olay acilisi ile ilk AI fix PR arasi ortalama dakika."),
        ["closed_by_ai_ratio"] = Metrics.CreateGauge("kentops_bff_kpi_closed_by_ai_ratio", "AI fix PR'i birlestikten sonra cozulen olaylarin orani (0..1)."),
        ["local_model_ratio"] = Metrics.CreateGauge("kentops_bff_kpi_local_model_ratio", "Lokal model orani (dis cagri yoksa 1)."),
    };

    /// <summary>Snapshot metric name and value for every KPI, in a fixed order. Null means no data.</summary>
    public static IReadOnlyList<(string Metric, double? Value)> Values(KpiValues kpi, double? localModelRatio) =>
    [
        ("alert_to_incident_ratio", kpi.AlertToIncidentRatio),
        ("incident_count", (double?)kpi.IncidentCount),
        ("mttr_minutes", kpi.MttrMinutes),
        ("time_to_detect_minutes", kpi.TimeToDetectMinutes),
        ("ai_response_seconds", kpi.AiResponseSeconds),
        ("review_minutes", kpi.ReviewMinutes),
        ("time_to_pr_minutes", kpi.TimeToPrMinutes),
        ("closed_by_ai_ratio", kpi.ClosedByAiRatio),
        ("local_model_ratio", localModelRatio),
    ];

    public static void Publish(KpiValues kpi, double? localModelRatio)
    {
        foreach (var (metric, value) in Values(kpi, localModelRatio))
        {
            Gauges[metric].Set(value ?? double.NaN);
        }
    }
}
