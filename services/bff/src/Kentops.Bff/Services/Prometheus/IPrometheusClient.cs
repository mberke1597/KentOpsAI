namespace Kentops.Bff.Services.Prometheus;

/// <summary>One element of an instant query result (vector).</summary>
public sealed record PromSample(IReadOnlyDictionary<string, string> Labels, double Value, DateTimeOffset Timestamp)
{
    public string? Label(string name) => Labels.TryGetValue(name, out var value) ? value : null;
}

/// <summary>One element of a range query result (matrix). Points are oldest first.</summary>
public sealed record PromSeries(IReadOnlyDictionary<string, string> Labels, IReadOnlyList<PromPoint> Points)
{
    public string? Label(string name) => Labels.TryGetValue(name, out var value) ? value : null;
}

public sealed record PromPoint(DateTimeOffset Ts, double Value);

/// <summary>
/// Read-only access to Prometheus over HTTP. A null result means "unavailable" (unreachable, timeout, error answer):
/// callers degrade to database data instead of failing. Results are cached for a short time (PrometheusOptions.CacheSeconds).
/// </summary>
public interface IPrometheusClient
{
    Task<IReadOnlyList<PromSample>?> InstantAsync(string query, CancellationToken cancellationToken);

    Task<IReadOnlyList<PromSeries>?> RangeAsync(
        string query, DateTimeOffset start, DateTimeOffset end, TimeSpan step, CancellationToken cancellationToken);
}
