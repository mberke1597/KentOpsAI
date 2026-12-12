using Kentops.Bff.Services.Prometheus;

namespace Kentops.Bff.Tests.Support;

/// <summary>
/// Prometheus stand-in. Answers are chosen by the first rule whose substring appears in the PromQL, so tests read like
/// "the error query of odeme-api returns 18.2". With <see cref="Down"/> set, every query is unavailable (null).
/// </summary>
public sealed class FakePrometheusClient : IPrometheusClient
{
    private readonly List<(string Contains, IReadOnlyList<PromSample> Samples)> _instant = new();
    private readonly List<(string Contains, IReadOnlyList<PromSeries> Series)> _range = new();

    public bool Down { get; set; }

    /// <summary>Every PromQL string that was asked, in order.</summary>
    public List<string> Asked { get; } = new();

    public void OnInstant(string contains, params PromSample[] samples) => _instant.Add((contains, samples));

    public void OnRange(string contains, params PromSeries[] series) => _range.Add((contains, series));

    public Task<IReadOnlyList<PromSample>?> InstantAsync(string query, CancellationToken cancellationToken)
    {
        Asked.Add(query);
        if (Down)
        {
            return Task.FromResult<IReadOnlyList<PromSample>?>(null);
        }

        var rule = _instant.FirstOrDefault(r => query.Contains(r.Contains, StringComparison.Ordinal));
        return Task.FromResult<IReadOnlyList<PromSample>?>(rule.Samples ?? Array.Empty<PromSample>());
    }

    public Task<IReadOnlyList<PromSeries>?> RangeAsync(
        string query, DateTimeOffset start, DateTimeOffset end, TimeSpan step, CancellationToken cancellationToken)
    {
        Asked.Add(query);
        if (Down)
        {
            return Task.FromResult<IReadOnlyList<PromSeries>?>(null);
        }

        var rule = _range.FirstOrDefault(r => query.Contains(r.Contains, StringComparison.Ordinal));
        return Task.FromResult<IReadOnlyList<PromSeries>?>(rule.Series ?? Array.Empty<PromSeries>());
    }

    /// <summary>One instant sample for a service (label service_name).</summary>
    public static PromSample Service(string service, double value, DateTimeOffset? at = null) =>
        new(new Dictionary<string, string> { ["service_name"] = service }, value, at ?? new DateTimeOffset(2026, 12, 12, 14, 33, 0, TimeSpan.Zero));

    /// <summary>One sample with arbitrary labels.</summary>
    public static PromSample Labelled(double value, params (string Name, string Value)[] labels) =>
        new(labels.ToDictionary(l => l.Name, l => l.Value), value, new DateTimeOffset(2026, 12, 12, 14, 33, 0, TimeSpan.Zero));

    /// <summary>One range series for a service with hourly or daily points.</summary>
    public static PromSeries ServiceSeries(string service, params (DateTimeOffset Ts, double Value)[] points) =>
        new(
            new Dictionary<string, string> { ["service_name"] = service },
            points.Select(p => new PromPoint(p.Ts, p.Value)).ToList());
}
