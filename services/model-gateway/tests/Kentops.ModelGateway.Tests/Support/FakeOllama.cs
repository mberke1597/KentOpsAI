using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Kentops.ModelGateway.Tests.Support;

/// <summary>
/// In-process stand-in for Ollama, installed as the primary handler of the gateway's Ollama HttpClient.
/// Records every request body and lets a test script the chat reply per attempt.
/// </summary>
public sealed class FakeOllama : HttpMessageHandler
{
    public const string ChatBodyJson =
        """
        {"model":"test-chat:1b","message":{"role":"assistant","content":"{\"hypothesis\":\"db pool\"}"},"done":true,
         "prompt_eval_count":11,"eval_count":7,"eval_duration":2000000,"prompt_eval_duration":1000000}
        """;

    private readonly object _lock = new();
    private readonly List<JsonNode> _chatBodies = [];
    private readonly List<JsonNode> _embedBodies = [];

    /// <summary>Dimension of the vectors returned by the fake embedder (the gateway must report this, not a constant).</summary>
    public int EmbedDim { get; set; } = 5;

    public HttpStatusCode TagsStatus { get; set; } = HttpStatusCode.OK;

    /// <summary>Optional script for /api/chat. Receives the 1-based attempt number. Null means the canned reply.</summary>
    public Func<int, CancellationToken, Task<HttpResponseMessage>>? ChatScript { get; set; }

    public int ChatCalls { get { lock (_lock) return _chatBodies.Count; } }

    public int EmbedCalls { get { lock (_lock) return _embedBodies.Count; } }

    public JsonNode LastChatBody
    {
        get { lock (_lock) return _chatBodies[^1]; }
    }

    public IReadOnlyList<JsonNode> ChatBodies
    {
        get { lock (_lock) return _chatBodies.ToList(); }
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        switch (path)
        {
            case "/api/chat":
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                int attempt;
                lock (_lock)
                {
                    _chatBodies.Add(body);
                    attempt = _chatBodies.Count;
                }
                if (ChatScript is not null)
                {
                    return await ChatScript(attempt, ct);
                }
                return Json(ChatBodyJson);
            }
            case "/api/embed":
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                lock (_lock) _embedBodies.Add(body);
                var count = body["input"]!.AsArray().Count;
                var vectors = Enumerable.Range(0, count)
                    .Select(i => "[" + string.Join(",", Enumerable.Repeat("0.25", EmbedDim)) + "]");
                return Json("{\"model\":\"test-embed\",\"embeddings\":[" + string.Join(",", vectors) + "]}");
            }
            case "/api/tags":
                return Json(
                    "{\"models\":[{\"name\":\"test-chat:1b\"},{\"name\":\"test-embed\"}]}",
                    TagsStatus);
            default:
                return Json("{}", HttpStatusCode.NotFound);
        }
    }
}
