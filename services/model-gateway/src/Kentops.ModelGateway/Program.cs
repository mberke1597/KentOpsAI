using Kentops.ModelGateway.Api;
using Kentops.ModelGateway.Configuration;
using Kentops.ModelGateway.Gateway;
using Kentops.ModelGateway.Observability;
using Kentops.ModelGateway.Ollama;
using Kentops.ModelGateway.Pii;
using Microsoft.Extensions.Options;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Prometheus;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<OllamaOptions>()
    .Bind(builder.Configuration.GetSection(OllamaOptions.Section))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<GatewayOptions>()
    .Bind(builder.Configuration.GetSection(GatewayOptions.Section))
    .ValidateDataAnnotations()
    .Validate(o => o.DefaultMaxTokens <= o.MaxTokens, "Gateway:DefaultMaxTokens must not exceed Gateway:MaxTokens.")
    .ValidateOnStart();

builder.Services.AddOptions<PiiOptions>()
    .Bind(builder.Configuration.GetSection(PiiOptions.Section))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddSingleton(sp =>
    PiiMasker.FromFile(sp.GetRequiredService<IOptions<PiiOptions>>().Value.PatternsPath));
builder.Services.AddSingleton<ConcurrencyGate>();
builder.Services.AddTransient<GatewayService>();

// The only outbound HTTP client in the service, and the only place the Ollama URL is used.
builder.Services.AddHttpClient<OllamaClient>((sp, client) =>
{
    var o = sp.GetRequiredService<IOptions<OllamaOptions>>().Value;
    client.BaseAddress = new Uri(o.BaseUrl);
    // Per-call timeout is enforced by OllamaClient (RequestTimeoutSeconds).
    client.Timeout = Timeout.InfiniteTimeSpan;
});

// OpenTelemetry traces to OTLP. Disabled with OTEL_SDK_DISABLED=true.
if (!string.Equals(builder.Configuration["OTEL_SDK_DISABLED"], "true", StringComparison.OrdinalIgnoreCase))
{
    var otlpEndpoint = builder.Configuration["OTLP_ENDPOINT"] ?? "http://otel-collector.observability.svc:4317";
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(r => r.AddService("kentops-model-gateway"))
        .WithTracing(t => t
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint)));
}

var app = builder.Build();

// Fail fast: load the PII pattern file at startup, not on the first request.
_ = app.Services.GetRequiredService<PiiMasker>();
LlmMetrics.Initialize();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapGet("/readyz", async (OllamaClient ollama, CancellationToken ct) =>
    await ollama.PingAsync(ct)
        ? Results.Ok(new { status = "ready" })
        : Results.Json(new { status = "ollama unreachable" }, statusCode: StatusCodes.Status503ServiceUnavailable));

app.MapGet("/v1/models", async (GatewayService gateway, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(new { models = await gateway.ListModelsAsync(ct) });
    }
    catch (OllamaTimeoutException)
    {
        return Problem(StatusCodes.Status504GatewayTimeout, "Ollama timed out.");
    }
    catch (OllamaUnavailableException)
    {
        return Problem(StatusCodes.Status502BadGateway, "Ollama failed.");
    }
});

app.MapPost("/v1/chat", async (ChatRequest request, GatewayService gateway, CancellationToken ct) =>
{
    var errors = request.Validate();
    if (errors.Count > 0)
    {
        return Results.ValidationProblem(errors);
    }
    try
    {
        return Results.Ok(await gateway.ChatAsync(request, ct));
    }
    catch (GatewayBusyException)
    {
        return Problem(StatusCodes.Status429TooManyRequests, "Concurrency limit reached.");
    }
    catch (OllamaTimeoutException)
    {
        return Problem(StatusCodes.Status504GatewayTimeout, "Ollama timed out.");
    }
    catch (OllamaUnavailableException)
    {
        return Problem(StatusCodes.Status502BadGateway, "Ollama failed.");
    }
});

app.MapPost("/v1/embed", async (EmbedRequest request, GatewayService gateway, CancellationToken ct) =>
{
    var errors = request.Validate();
    if (errors.Count > 0)
    {
        return Results.ValidationProblem(errors);
    }
    try
    {
        var result = await gateway.EmbedAsync(request, ct);
        return Results.Ok(result);
    }
    catch (GatewayBusyException)
    {
        return Problem(StatusCodes.Status429TooManyRequests, "Concurrency limit reached.");
    }
    catch (OllamaTimeoutException)
    {
        return Problem(StatusCodes.Status504GatewayTimeout, "Ollama timed out.");
    }
    catch (OllamaUnavailableException)
    {
        return Problem(StatusCodes.Status502BadGateway, "Ollama failed.");
    }
});

app.MapMetrics();

app.Run();

static IResult Problem(int status, string title) =>
    Results.Problem(title: title, statusCode: status);

// Exposed for WebApplicationFactory in the test project.
public partial class Program;
