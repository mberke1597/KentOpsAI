using Kentops.Bff.Auditing;
using Kentops.Bff.Auth;
using Kentops.Bff.Domain.Json;
using Kentops.Bff.Endpoints;
using Kentops.Bff.Hosting;
using Kentops.Bff.Knowledge;
using Kentops.Bff.Realtime;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Infrastructure.Redis;
using Kentops.Bff.Observability;
using Kentops.Bff.Services;
using Kentops.Bff.Webhooks;
using Kentops.Bff.Workers;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Json;
using Prometheus;

if (args.Contains(MigrationRunner.Flag, StringComparer.Ordinal))
{
    return await MigrationRunner.RunAsync(args);
}

if (args.Contains(KnowledgeReindexRunner.Flag, StringComparer.Ordinal))
{
    return await KnowledgeReindexRunner.RunAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<InternalOptions>(builder.Configuration.GetSection(InternalOptions.SectionName));
builder.Services.Configure<TopologyOptions>(builder.Configuration.GetSection(TopologyOptions.SectionName));
builder.Services.AddKentOpsPersistence(builder.Configuration);
builder.Services.AddKentOpsRedis(builder.Configuration);
builder.Services.AddKentOpsKnowledge(builder.Configuration);
builder.Services.AddHostedService<TopologySeeder>();

builder.Services.AddScoped<AlertIngestService>();
builder.Services.AddScoped<IncidentService>();
builder.Services.AddScoped<IncidentArtifactService>();
builder.Services.AddScoped<OpsRecordService>();
builder.Services.AddScoped<BffQueries>();
builder.Services.AddOpsRead(builder.Configuration);
builder.Services.AddKentOpsWebhooks(builder.Configuration);
// Always registered so tests can drain deterministically; hosted only when Workers:Enabled is true.
builder.Services.AddSingleton<OutboxPublisher>();
builder.Services.AddSingleton<IncidentCreationGate>();

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(options => KentOpsJson.ConfigureHttp(options.SerializerOptions));
builder.Services.AddOpenApi();

builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres")
    .AddCheck<RedisHealthCheck>("redis");

// SignalR with the Redis backplane, so every BFF replica delivers hub messages to its own clients.
builder.Services.AddSignalR()
    .AddStackExchangeRedis(builder.Configuration[RedisRegistration.ConnectionStringKey]!);

if (builder.Configuration.GetValue("Workers:Enabled", true))
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxPublisher>());
    builder.Services.AddHostedService<IncidentEventsConsumer>();
}

builder.Services.AddKentOpsTelemetry(builder.Configuration);

var app = builder.Build();

// Outermost: sees the final status code, including errors turned into problem responses.
app.UseMiddleware<InternalAuditMiddleware>();
app.UseMiddleware<EvidenceBodyLimitMiddleware>();
app.UseExceptionHandler();
app.UseHttpMetrics();

app.MapOpenApi();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).WithName("healthz").ExcludeFromDescription();
app.MapHealthChecks("/readyz").ExcludeFromDescription();
app.MapMetrics().ExcludeFromDescription();

app.MapInternalEndpoints();
app.MapWebhookEndpoints();
app.MapBffEndpoints();
app.MapKnowledgeEndpoints();
app.MapOpsReadEndpoints();
app.MapIncidentReadEndpoints();
app.MapHub<OpsHub>(OpsHub.Route);

app.Run();
return 0;

// Lets the test project reference the entry point for WebApplicationFactory.
public partial class Program;
