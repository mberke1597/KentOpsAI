using System.Net;
using System.Net.Http.Json;
using Kentops.ModelGateway.Tests.Support;

namespace Kentops.ModelGateway.Tests;

public sealed class ResilienceTests
{
    private static object ChatBody(string agent) => new
    {
        agent,
        task = "t",
        messages = new[] { new { role = "user", content = "x" } },
    };

    [Fact]
    public async Task Chat_ConnectionFailureThenSuccess_RetriesOnce()
    {
        var fake = new FakeOllama
        {
            ChatScript = (attempt, _) => attempt == 1
                ? throw new HttpRequestException("connection refused")
                : Task.FromResult(FakeOllama.Json(FakeOllama.ChatBodyJson)),
        };
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/chat", ChatBody("retry-connect"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(2, fake.ChatCalls);
    }

    [Fact]
    public async Task Chat_5xxThenSuccess_RetriesOnce()
    {
        var fake = new FakeOllama
        {
            ChatScript = (attempt, _) => Task.FromResult(attempt == 1
                ? FakeOllama.Json("{}", HttpStatusCode.InternalServerError)
                : FakeOllama.Json(FakeOllama.ChatBodyJson)),
        };
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/chat", ChatBody("retry-5xx"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(2, fake.ChatCalls);
    }

    [Fact]
    public async Task Chat_5xxTwice_Returns502()
    {
        var fake = new FakeOllama
        {
            ChatScript = (_, _) => Task.FromResult(FakeOllama.Json("{}", HttpStatusCode.ServiceUnavailable)),
        };
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/chat", ChatBody("fail-5xx"));

        Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
        Assert.Equal(2, fake.ChatCalls);
    }

    [Fact]
    public async Task Chat_Ollama4xx_Returns502_WithoutRetry()
    {
        var fake = new FakeOllama
        {
            ChatScript = (_, _) => Task.FromResult(FakeOllama.Json("{\"error\":\"model not found\"}", HttpStatusCode.NotFound)),
        };
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/chat", ChatBody("fail-4xx"));

        Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
        Assert.Equal(1, fake.ChatCalls);
    }

    [Fact]
    public async Task Chat_OllamaTimeout_Returns504_WithoutRetry()
    {
        var fake = new FakeOllama
        {
            ChatScript = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return FakeOllama.Json(FakeOllama.ChatBodyJson);
            },
        };
        using var factory = new GatewayFactory(fake, new GatewaySettings { RequestTimeoutSeconds = 1 });
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/chat", ChatBody("timeout-agent"));

        Assert.Equal(HttpStatusCode.GatewayTimeout, resp.StatusCode);
        Assert.Equal(1, fake.ChatCalls);
    }

    [Fact]
    public async Task Chat_Saturated_Returns429_WhenQueueWaitExceeded()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var fake = new FakeOllama
        {
            ChatScript = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return FakeOllama.Json(FakeOllama.ChatBodyJson);
            },
        };
        using var factory = new GatewayFactory(fake, new GatewaySettings { MaxConcurrency = 1, QueueWaitSeconds = 0 });
        using var client = factory.CreateClient();

        var first = client.PostAsJsonAsync("/v1/chat", ChatBody("saturate-first"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await client.PostAsJsonAsync("/v1/chat", ChatBody("saturate-second"));
        Assert.Equal((HttpStatusCode)429, second.StatusCode);

        release.SetResult();
        var firstResp = await first;
        Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);
        Assert.Equal(1, fake.ChatCalls);
    }

    [Fact]
    public async Task Startup_FailsWhenChatModelMissing()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake, new GatewaySettings { ChatModel = "" });

        Assert.ThrowsAny<Exception>(() => factory.CreateClient());
    }
}
