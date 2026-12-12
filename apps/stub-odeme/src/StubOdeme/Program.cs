using StubOdeme.Payments;
using StubOdeme.Pool;
using StubOdeme.SelfTraffic;
using StubOdeme.Telemetry;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var poolMax = int.TryParse(config["DB_POOL_MAX"], out var parsedMax) ? parsedMax : 10;
builder.Services.AddSingleton(_ => new ConnectionPool(poolMax));
builder.Services.AddSingleton<PoolMetrics>();

var selfTraffic = !(bool.TryParse(config["SELF_TRAFFIC"], out var selfTrafficValue) && !selfTrafficValue);
if (selfTraffic)
{
    var selfBaseUrl = config["SELF_BASE_URL"] ?? "http://localhost:8080";
    builder.Services.AddHttpClient(SelfTrafficService.ClientName, client => client.BaseAddress = new Uri(selfBaseUrl));
    builder.Services.AddHostedService<SelfTrafficService>();
}

builder.AddStubOdemeTelemetry();

var app = builder.Build();

// Create the pool gauges at startup, not on the first payment.
_ = app.Services.GetRequiredService<PoolMetrics>();

app.MapStubOdemeEndpoints();
app.Run();

// Lets the test project reference the entry point for WebApplicationFactory.
public partial class Program { }
