using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Kentops.ModelGateway.Tests.Support;

namespace Kentops.ModelGateway.Tests;

public sealed class EmbedHealthTests
{
    [Fact]
    public async Task Embed_DimIsReadFromOutput_NotHardCoded()
    {
        var fake = new FakeOllama { EmbedDim = 5 };
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/embed", new { agent = "embed-agent", texts = new[] { "a", "b" } });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonNode>();
        Assert.Equal("test-embed", body!["model"]!.GetValue<string>());
        Assert.Equal(5, body["dim"]!.GetValue<int>());
        var vectors = body["vectors"]!.AsArray();
        Assert.Equal(2, vectors.Count);
        Assert.All(vectors, v => Assert.Equal(5, v!.AsArray().Count));
    }

    [Fact]
    public async Task Embed_SendsEmbedModelAndInputs()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/v1/embed", new { agent = "embed-agent", texts = new[] { "tek metin" } });

        Assert.Equal(1, fake.EmbedCalls);
    }

    [Fact]
    public async Task Embed_EmptyTexts_Returns400()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/v1/embed", new { agent = "embed-agent", texts = Array.Empty<string>() });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal(0, fake.EmbedCalls);
    }

    [Fact]
    public async Task Models_ReturnsLocalModelNames()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var body = await client.GetFromJsonAsync<JsonNode>("/v1/models");

        Assert.Equal(new[] { "test-chat:1b", "test-embed" },
            body!["models"]!.AsArray().Select(m => m!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task Healthz_Returns200()
    {
        using var factory = new GatewayFactory(new FakeOllama());
        using var client = factory.CreateClient();

        var resp = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Readyz_Returns200_WhenOllamaAnswers()
    {
        using var factory = new GatewayFactory(new FakeOllama());
        using var client = factory.CreateClient();

        var resp = await client.GetAsync("/readyz");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Readyz_Returns503_WhenOllamaFails()
    {
        using var factory = new GatewayFactory(new FakeOllama { TagsStatus = HttpStatusCode.InternalServerError });
        using var client = factory.CreateClient();

        var resp = await client.GetAsync("/readyz");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
    }
}
