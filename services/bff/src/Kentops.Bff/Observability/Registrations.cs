using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Infrastructure.Redis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using OpenTelemetry.Exporter;
using Prometheus;

namespace Kentops.Bff.Observability;

/// <summary>Prometheus metrics of the BFF (prometheus-net default registry, scraped on /metrics).</summary>
public static class OutboxMetrics
{
    /// <summary>Outbox rows with published_at NULL, refreshed by OutboxPublisher on every drain.</summary>
    public static readonly Gauge Pending = Metrics.CreateGauge(
        "kentops_bff_outbox_pending",
        "Outbox messages not yet published to Redis Streams.");
}

public static class TelemetryRegistration
{
    public const string ServiceName = "kentops-bff";
    public const string DefaultOtlpEndpoint = "http://otel-collector.observability.svc:4317";

    /// <summary>OpenTelemetry traces and metrics (ASP.NET Core + HttpClient instrumentation, OTLP). Off when OTEL_SDK_DISABLED=true.</summary>
    public static IServiceCollection AddKentOpsTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.Equals(configuration["OTEL_SDK_DISABLED"], "true", StringComparison.OrdinalIgnoreCase))
        {
            return services;
        }

        var endpoint = new Uri(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] ?? DefaultOtlpEndpoint);
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddOtlpExporter(o => { o.Endpoint = endpoint; o.Protocol = OtlpExportProtocol.Grpc; }))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddOtlpExporter(o => { o.Endpoint = endpoint; o.Protocol = OtlpExportProtocol.Grpc; }));
        return services;
    }
}

/// <summary>Readiness: Postgres answers a connection check.</summary>
internal sealed class PostgresHealthCheck(IServiceScopeFactory scopes) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KentOpsDbContext>();
            return await db.Database.CanConnectAsync(cancellationToken)
                ? HealthCheckResult.Healthy("postgres reachable")
                : HealthCheckResult.Unhealthy("postgres not reachable");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("postgres check failed", ex);
        }
    }
}

/// <summary>Readiness: Redis answers PING.</summary>
internal sealed class RedisHealthCheck(IRedisProbe probe) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        await probe.IsAvailableAsync(cancellationToken)
            ? HealthCheckResult.Healthy("redis reachable")
            : HealthCheckResult.Unhealthy("redis not reachable");
}
