using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace StubOdeme.Telemetry;

public static class OpenTelemetrySetup
{
    public const string DefaultOtlpEndpoint = "http://otel-collector.observability.svc:4317";
    private const int MetricExportIntervalMs = 5000;

    /// <summary>
    /// Traces, metrics and logs over OTLP gRPC. Set OTEL_SDK_DISABLED=true to skip the exporters (used by tests).
    /// Code defaults below are overridden by OTEL_RESOURCE_ATTRIBUTES / OTEL_SERVICE_NAME.
    /// </summary>
    public static WebApplicationBuilder AddStubOdemeTelemetry(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var exportersEnabled = !(bool.TryParse(config["OTEL_SDK_DISABLED"], out var disabled) && disabled);
        var endpoint = config["OTEL_EXPORTER_OTLP_ENDPOINT"] ?? DefaultOtlpEndpoint;
        var version = config["APP_VERSION"] ?? "1.0.0";

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName: "odeme-api", serviceNamespace: "demo-city", serviceVersion: version)
                .AddAttributes(new Dictionary<string, object>
                {
                    ["deployment.environment"] = "demo",
                    ["kentops.team"] = "odeme",
                    ["kentops.service_type"] = "api",
                    ["kentops.synthetic"] = false,
                })
                .AddEnvironmentVariableDetector())
            .WithTracing(tracing =>
            {
                tracing.AddAspNetCoreInstrumentation();
                tracing.AddHttpClientInstrumentation();
                if (exportersEnabled)
                {
                    tracing.AddOtlpExporter(options => ConfigureOtlp(options, endpoint));
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter("Microsoft.AspNetCore.Hosting");
                metrics.AddMeter(PoolMetrics.MeterName);
                if (exportersEnabled)
                {
                    metrics.AddOtlpExporter((options, reader) =>
                    {
                        ConfigureOtlp(options, endpoint);
                        reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = MetricExportIntervalMs;
                    });
                }
            });

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeScopes = true;
            logging.IncludeFormattedMessage = true;
            logging.ParseStateValues = true;
            if (exportersEnabled)
            {
                logging.AddOtlpExporter(options => ConfigureOtlp(options, endpoint));
            }
        });

        return builder;
    }

    private static void ConfigureOtlp(OtlpExporterOptions options, string endpoint)
    {
        options.Endpoint = new Uri(endpoint);
        options.Protocol = OtlpExportProtocol.Grpc;
    }
}
