using Kentops.Bff.Services.Ops;
using Kentops.Bff.Services.Prometheus;
using Microsoft.Extensions.Options;

namespace Kentops.Bff.Services;

/// <summary>DI registration of the executive dashboard read surface, Prometheus access and the KPI worker.</summary>
public static class OpsReadRegistration
{
    public static IServiceCollection AddOpsRead(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<PrometheusOptions>(configuration.GetSection(PrometheusOptions.SectionName));
        services.Configure<AiUsageOptions>(configuration.GetSection(AiUsageOptions.SectionName));

        services.AddMemoryCache();
        // The HttpClient timeout is a backstop; PrometheusClient also enforces TimeoutSeconds per request.
        services.AddHttpClient<IPrometheusClient, PrometheusClient>((sp, http) =>
            http.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<PrometheusOptions>>().Value.TimeoutSeconds + 1));

        services.Configure<Kentops.Bff.Domain.Knowledge.ModelGatewayOptions>(configuration.GetSection(Kentops.Bff.Domain.Knowledge.ModelGatewayOptions.SectionName));
        services.AddHttpClient<IGatewayModels, GatewayModelsClient>((sp, http) =>
        {
            http.BaseAddress = new Uri(sp.GetRequiredService<IOptions<Kentops.Bff.Domain.Knowledge.ModelGatewayOptions>>().Value.Url);
            http.Timeout = TimeSpan.FromSeconds(5);
        });

        services.AddScoped<OpsCatalogReader>();
        services.AddScoped<ServiceMetricsReader>();
        services.AddScoped<OpsReadService>();
        services.Configure<MapOptions>(configuration.GetSection(MapOptions.SectionName));
        services.AddSingleton<GeoCatalog>();
        services.AddScoped<MapFeaturesService>();
        services.AddScoped<OpsStatsService>();

        // Hosted only when Workers:Enabled is true, like the outbox publisher and the incidents consumer.
        if (configuration.GetValue("Workers:Enabled", true))
        {
            services.AddHostedService<KpiSnapshotWorker>();
        }

        return services;
    }
}
