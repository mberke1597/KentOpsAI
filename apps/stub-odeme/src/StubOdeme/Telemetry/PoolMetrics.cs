using System.Diagnostics.Metrics;
using StubOdeme.Pool;

namespace StubOdeme.Telemetry;

/// <summary>Custom instruments. Gauges read the pool on every collection, so values are always current.</summary>
public sealed class PoolMetrics : IDisposable
{
    public const string MeterName = "StubOdeme.Pool";
    public const string PoolName = "main";

    private readonly Meter _meter;

    public PoolMetrics(ConnectionPool pool)
    {
        _meter = new Meter(MeterName, "1.0.0");
        var poolTag = new KeyValuePair<string, object?>("db.client.connection.pool.name", PoolName);

        _meter.CreateObservableGauge(
            "db.client.connection.count",
            () => new[]
            {
                new Measurement<int>(pool.Used, poolTag, new KeyValuePair<string, object?>("db.client.connection.state", "used")),
                new Measurement<int>(pool.Idle, poolTag, new KeyValuePair<string, object?>("db.client.connection.state", "idle")),
            },
            description: "Number of connections in the simulated pool, by state.");

        _meter.CreateObservableGauge(
            "db.client.connection.max",
            () => new Measurement<int>(pool.Max, poolTag),
            description: "Maximum number of connections in the simulated pool.");

        PaymentFailed = _meter.CreateCounter<long>(
            "kentops.business.payment.failed",
            description: "Payment requests that failed (for example, pool exhausted).");
    }

    public Counter<long> PaymentFailed { get; }

    public void Dispose() => _meter.Dispose();
}
