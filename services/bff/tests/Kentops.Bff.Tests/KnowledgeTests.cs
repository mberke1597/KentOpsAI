using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Knowledge;
using Kentops.Bff.Services;
using Kentops.Bff.Tests.Support;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Reindex of docs/knowledge (idempotent, stale chunks removed), the markdown chunker and the embedding dimension guard.</summary>
public sealed class KnowledgeTests : IDisposable
{
    private readonly List<string> _temp = new();

    public void Dispose()
    {
        foreach (var dir in _temp)
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private string TempCorpus()
    {
        var root = Path.Combine(Path.GetTempPath(), "kentops-knowledge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "runbooks"));
        _temp.Add(root);
        return root;
    }

    [Fact]
    public async Task Reindex_ChunksTheRepositoryCorpus_AndIsIdempotent()
    {
        using var factory = new BffFactory();
        using var client = factory.CreateClient();

        var first = await client.PostAsync("/internal/knowledge/reindex", null);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var chunks = (await first.JsonAsync()).GetProperty("chunks").GetInt32();
        Assert.True(chunks > 0);
        var embeddedAfterFirst = factory.Embeddings.TextsEmbedded;
        Assert.True(embeddedAfterFirst > 0);
        Assert.All(factory.Knowledge.All, c => Assert.Equal(KnowledgeSourceTypes.Runbook, c.SourceType));
        Assert.All(factory.Knowledge.All, c => Assert.NotNull(c.Team));

        var second = await client.PostAsync("/internal/knowledge/reindex", null);
        Assert.Equal(chunks, (await second.JsonAsync()).GetProperty("chunks").GetInt32());
        Assert.Equal(embeddedAfterFirst, factory.Embeddings.TextsEmbedded);
        Assert.Equal(chunks, factory.Knowledge.All.Count);
    }

    [Fact]
    public async Task Reindex_RemovesChunksOfSectionsThatDisappeared()
    {
        var root = TempCorpus();
        var file = Path.Combine(root, "runbooks", "demo.md");
        await File.WriteAllTextAsync(file, "---\nid: demo\ntitle: Demo\nteam: odeme\nserviceType: api\nalertnames: [A]\ntags: []\n---\n\n## Belirtiler\n\nBir.\n\n## Adımlar\n\nİki.\n");
        using var factory = new BffFactory { KnowledgePath = root };
        using var client = factory.CreateClient();
        await client.PostAsync("/internal/knowledge/reindex", null);
        Assert.Equal(2, factory.Knowledge.All.Count);

        await File.WriteAllTextAsync(file, "---\nid: demo\ntitle: Demo\nteam: odeme\nserviceType: api\nalertnames: []\ntags: []\n---\n\n## Belirtiler\n\nBir.\n");
        var response = await client.PostAsync("/internal/knowledge/reindex", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Single(factory.Knowledge.All);
        Assert.Contains("Bir.", factory.Knowledge.All[0].Text);
    }

    [Fact]
    public async Task Reindex_WithoutKnowledgePath_IsUnprocessable()
    {
        using var factory = new BffFactory { KnowledgePath = Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N")) };
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/internal/knowledge/reindex", null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Reindex_RequiresTheInternalTokenWhenConfigured()
    {
        using var factory = new BffFactory("secret-token");
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/internal/knowledge/reindex", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Indexer_SkipsReadmeFiles()
    {
        var root = TempCorpus();
        await File.WriteAllTextAsync(Path.Combine(root, "runbooks", "README.md"), "# Açıklama\n\n## Bölüm\n\nYok sayılmalı.\n");
        using var factory = new BffFactory { KnowledgePath = root };
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/internal/knowledge/reindex", null);

        Assert.Equal(0, (await response.JsonAsync()).GetProperty("chunks").GetInt32());
        Assert.Empty(factory.Knowledge.All);
    }

    [Fact]
    public void Chunker_ReadsFrontMatter_SplitsSections_AndPacksLongSections()
    {
        var longParagraph = string.Join("\n\n", Enumerable.Repeat(new string('x', 600), 6));
        var text = "---\nid: long-one\ntitle: Uzun\nteam: su\nserviceType: db\nalertnames: [X, Y]\ntags: [a]\n---\n\n## Bir\n\nKısa.\n\n## İki\n\n" + longParagraph + "\n";

        var chunks = MarkdownChunker.Chunk("long-one.md", text, KnowledgeSourceTypes.Runbook);

        Assert.True(chunks.Count >= 3, "a long section must be split");
        Assert.All(chunks, c => Assert.StartsWith("# Uzun", c.Text));
        Assert.All(chunks, c => Assert.True(c.Text.Length <= MarkdownChunker.MaxChars + "# Uzun\n\n".Length + 1));
        Assert.Contains("\"alertnames\":[\"X\",\"Y\"]", chunks[0].MetadataJson);
        Assert.Equal("su", MarkdownChunker.TeamOf("long-one.md", text));
    }

    [Fact]
    public void Chunker_ContentHash_ChangesWithTextAndPosition()
    {
        var a = MarkdownChunker.ContentHash("runbook", "runbooks/x", 0, "metin");
        Assert.Equal(a, MarkdownChunker.ContentHash("runbook", "runbooks/x", 0, "metin"));
        Assert.NotEqual(a, MarkdownChunker.ContentHash("runbook", "runbooks/x", 1, "metin"));
        Assert.NotEqual(a, MarkdownChunker.ContentHash("runbook", "runbooks/x", 0, "metin."));
    }

    [Fact]
    public void Dimension_Verify_FailsClearlyWhenAnySourceDisagrees()
    {
        var ok = new EmbeddingBatch("m", 8, [new float[8]]);
        EmbeddingDimensions.Verify(8, 8, ok);

        var gateway = Assert.Throws<KnowledgeDimensionMismatchException>(() => EmbeddingDimensions.Verify(8, 8, new EmbeddingBatch("m", 4, [new float[4]])));
        Assert.Contains("Embedding:Dim is 8", gateway.Message);

        var column = Assert.Throws<KnowledgeDimensionMismatchException>(() => EmbeddingDimensions.Verify(8, 1024, ok));
        Assert.Contains("vector(1024)", column.Message);
    }

    [Fact]
    public void Dimension_Require_FailsWhenUnset()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => EmbeddingDimensions.Require(new EmbeddingOptions()));
        Assert.Contains("Embedding__Dim", ex.Message);
    }

    [Fact]
    public async Task FakeStore_ReturnsOnlyApprovedSkillCards()
    {
        var store = new FakeKnowledgeStore { ApprovedSkillCardVersion = (_, _) => Task.FromResult(false) };
        var vector = FakeEmbeddingClient.Vector("kart", store.Dimension);
        await store.InsertAsync(
        [
            new KnowledgeChunk(KnowledgeSourceTypes.SkillCard, "sc-draft", 1, 0, "odeme", "taslak", "h1", vector, "{}"),
            new KnowledgeChunk(KnowledgeSourceTypes.Runbook, "runbooks/a", null, 0, "odeme", "runbook", "h2", vector, "{}"),
        ], CancellationToken.None);

        var hits = await store.SearchAsync(vector, new KnowledgeSearchFilter(), CancellationToken.None);
        Assert.Single(hits);
        Assert.Equal(KnowledgeSourceTypes.Runbook, hits[0].SourceType);

        store.ApprovedSkillCardVersion = (id, v) => Task.FromResult(id == "sc-draft" && v == 1);
        hits = await store.SearchAsync(vector, new KnowledgeSearchFilter(), CancellationToken.None);
        Assert.Equal(2, hits.Count);
    }

    [Fact]
    public async Task GatewayEmbeddingClient_PostsAgentBff_ToV1Embed()
    {
        var handler = new CapturingHandler(_ =>
        {
            var vectors = new[] { new[] { 0.5, 0.25, 0.125 }, new[] { 0.1, 0.2, 0.3 } };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { model = "bge-m3", dim = 3, vectors }),
            };
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://model-gateway.kentops.svc:8080") };
        var client = new GatewayEmbeddingClient(http);

        var batch = await client.EmbedAsync(["bir", "iki"], CancellationToken.None);

        Assert.Equal("/v1/embed", handler.LastRequest!.RequestUri!.AbsolutePath);
        var sent = JsonDocument.Parse(handler.LastBody).RootElement;
        Assert.Equal("bff", sent.GetProperty("agent").GetString());
        Assert.Equal(2, batch.Vectors.Count);
        Assert.Equal(3, batch.Dim);
    }

    [Fact]
    public async Task GatewayEmbeddingClient_MapsGatewayFailureToBadGateway()
    {
        var handler = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://model-gateway.kentops.svc:8080") };
        var client = new GatewayEmbeddingClient(http);

        var ex = await Assert.ThrowsAsync<ApiException>(() => client.EmbedAsync(["x"], CancellationToken.None));
        Assert.Equal(502, ex.StatusCode);
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
