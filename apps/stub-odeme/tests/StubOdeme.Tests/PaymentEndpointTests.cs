using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using StubOdeme.Pool;

namespace StubOdeme.Tests;

public sealed class PaymentEndpointTests
{
    /// <summary>Builds the app with a small pool, no self traffic and no OTLP exporters.</summary>
    private static WebApplicationFactory<Program> CreateFactory(int poolMax) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DB_POOL_MAX", poolMax.ToString());
            builder.UseSetting("SELF_TRAFFIC", "false");
            builder.UseSetting("OTEL_SDK_DISABLED", "true");
        });

    [Fact]
    public async Task Root_ServesTurkishPaymentPage()
    {
        using var factory = CreateFactory(2);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Ödeme yap", html);
        Assert.Contains("/api/pay", html);
        Assert.DoesNotContain("http://", html);
        Assert.DoesNotContain("https://", html);
    }

    [Fact]
    public async Task Healthz_ReturnsOk()
    {
        using var factory = CreateFactory(2);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Pay_ReturnsApprovedWhenPoolHasCapacity()
    {
        using var factory = CreateFactory(2);
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/api/pay", content: null);
        var body = await response.Content.ReadFromJsonAsync<PayResponse>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("approved", body!.Status);
        Assert.False(string.IsNullOrWhiteSpace(body.PaymentId));
    }

    [Fact]
    public async Task Pay_Returns503WhenPoolIsExhausted()
    {
        using var factory = CreateFactory(2);
        using var client = factory.CreateClient();

        await client.PostAsync("/chaos/leak", content: null);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/pay", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/pay", null)).StatusCode);

        var response = await client.PostAsync("/api/pay", content: null);
        var body = await response.Content.ReadFromJsonAsync<PayResponse>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("rejected", body!.Status);
        Assert.Equal("PoolExhausted", body.ErrorType);
    }

    [Fact]
    public async Task Chaos_Leak_ThenPay_LeaksOneConnectionPerRequest()
    {
        using var factory = CreateFactory(5);
        using var client = factory.CreateClient();

        var leakState = await (await client.PostAsync("/chaos/leak", null)).Content.ReadFromJsonAsync<PoolState>();
        Assert.True(leakState!.LeakMode);

        await client.PostAsync("/api/pay", null);
        await client.PostAsync("/api/pay", null);

        var pool = factory.Services.GetRequiredService<ConnectionPool>();
        Assert.Equal(2, pool.LeakedConnections);
        Assert.Equal(2, pool.Used);
    }

    [Fact]
    public async Task Chaos_Reset_FreesPoolAndReturnsState()
    {
        using var factory = CreateFactory(2);
        using var client = factory.CreateClient();
        await client.PostAsync("/chaos/leak", null);
        await client.PostAsync("/api/pay", null);
        await client.PostAsync("/api/pay", null);

        var state = await (await client.PostAsync("/chaos/reset", null)).Content.ReadFromJsonAsync<PoolState>();

        Assert.Equal(new PoolState(2, 0, 2, false, 0), state);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/pay", null)).StatusCode);
    }

    private sealed record PayResponse(string Status, string? PaymentId, string? ErrorType);
}
