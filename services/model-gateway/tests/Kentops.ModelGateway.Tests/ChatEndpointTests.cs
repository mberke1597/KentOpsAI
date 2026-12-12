using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Kentops.ModelGateway.Tests.Support;

namespace Kentops.ModelGateway.Tests;

public sealed class ChatEndpointTests
{
    private static object Request(string agent, string content, object? extra = null) => new
    {
        agent,
        task = "root-cause",
        messages = new[] { new { role = "user", content } },
        extra,
    };

    [Fact]
    public async Task Chat_HappyPath_MapsOllamaReplyToContract()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/chat", Request("happy-agent", "Merhaba"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonNode>();
        Assert.Equal("{\"hypothesis\":\"db pool\"}", body!["text"]!.GetValue<string>());
        Assert.Equal("test-chat:1b", body["model"]!.GetValue<string>());
        Assert.Equal(11, body["promptTokens"]!.GetValue<int>());
        Assert.Equal(7, body["completionTokens"]!.GetValue<int>());
        Assert.Equal(3, body["gpuMs"]!.GetValue<long>()); // (2_000_000 + 1_000_000) ns
        Assert.True(body["latencyMs"]!.GetValue<long>() >= 0);
        Assert.Equal(0, body["masked"]!["count"]!.GetValue<int>());
        Assert.Empty(body["masked"]!["kinds"]!.AsArray());
    }

    [Fact]
    public async Task Chat_NumPredictAlwaysSent_DefaultWhenMaxTokensOmitted()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake, new GatewaySettings { DefaultMaxTokens = 512 });
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/v1/chat", Request("default-agent", "x"));

        var body = fake.LastChatBody;
        Assert.Equal(512, body["options"]!["num_predict"]!.GetValue<int>());
        Assert.False(body["stream"]!.GetValue<bool>());
        Assert.Equal("test-chat:1b", body["model"]!.GetValue<string>());
        Assert.Equal(0.2, body["options"]!["temperature"]!.GetValue<double>());
    }

    [Fact]
    public async Task Chat_MaxTokensAboveMaximum_IsClampedToConfiguredMaximum()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake, new GatewaySettings { MaxTokens = 1024 });
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/v1/chat", new
        {
            agent = "clamp-agent",
            task = "t",
            maxTokens = 5000,
            messages = new[] { new { role = "user", content = "x" } },
        });

        Assert.Equal(1024, fake.LastChatBody["options"]!["num_predict"]!.GetValue<int>());
    }

    [Fact]
    public async Task Chat_MaxTokensBelowMaximum_IsPassedThrough()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/v1/chat", new
        {
            agent = "pass-agent",
            task = "t",
            maxTokens = 100,
            messages = new[] { new { role = "user", content = "x" } },
        });

        Assert.Equal(100, fake.LastChatBody["options"]!["num_predict"]!.GetValue<int>());
    }

    [Fact]
    public async Task Chat_FormatJson_IsForwardedAsFormatString()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/v1/chat", new
        {
            agent = "json-agent",
            task = "t",
            format = "json",
            messages = new[] { new { role = "user", content = "x" } },
        });

        Assert.Equal("json", fake.LastChatBody["format"]!.GetValue<string>());
    }

    [Fact]
    public async Task Chat_JsonSchema_IsForwardedAsFormatObject()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();
        var schema = new
        {
            type = "object",
            required = new[] { "hypothesis" },
            properties = new { hypothesis = new { type = "string" } },
        };

        var resp = await client.PostAsJsonAsync("/v1/chat", new
        {
            agent = "schema-agent",
            task = "t",
            jsonSchema = schema,
            messages = new[] { new { role = "user", content = "x" } },
        });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var format = fake.LastChatBody["format"]!.AsObject();
        Assert.Equal("object", format["type"]!.GetValue<string>());
        Assert.Equal("string", format["properties"]!["hypothesis"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Chat_MasksPiiBeforeOllama_AndReportsCounts()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/chat",
            Request("pii-agent", "Kullanici ayse.demir@example.com tckn=12345678901 tel 0532 123 45 67"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var sent = fake.LastChatBody["messages"]![0]!["content"]!.GetValue<string>();
        Assert.DoesNotContain("ayse.demir", sent);
        Assert.DoesNotContain("12345678901", sent);
        Assert.Equal("Kullanici [EMAIL] tckn=[TCKN] tel [PHONE]", sent);

        var body = await resp.Content.ReadFromJsonAsync<JsonNode>();
        Assert.Equal(3, body!["masked"]!["count"]!.GetValue<int>());
        Assert.Equal(new[] { "EMAIL", "PHONE", "TCKN" },
            body["masked"]!["kinds"]!.AsArray().Select(k => k!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task Chat_IgnoresUnknownRequestProperties_AndModelOverride()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/chat", Request("extra-agent", "x", new { model = "some-other:70b" }));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("test-chat:1b", fake.LastChatBody["model"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"task":"t","messages":[{"role":"user","content":"x"}]}""")]
    [InlineData("""{"agent":"a","task":"t","messages":[]}""")]
    [InlineData("""{"agent":"a","task":"t"}""")]
    public async Task Chat_InvalidBody_Returns400(string json)
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsync("/v1/chat",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal(0, fake.ChatCalls);
    }

    [Fact]
    public async Task Chat_InvalidRoleOrTemperature_Returns400()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var badRole = await client.PostAsJsonAsync("/v1/chat", new
        {
            agent = "a", task = "t",
            messages = new[] { new { role = "tool", content = "x" } },
        });
        var badTemp = await client.PostAsJsonAsync("/v1/chat", new
        {
            agent = "a", task = "t", temperature = 3.5,
            messages = new[] { new { role = "user", content = "x" } },
        });

        Assert.Equal(HttpStatusCode.BadRequest, badRole.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badTemp.StatusCode);
        Assert.Equal(0, fake.ChatCalls);
    }
}
