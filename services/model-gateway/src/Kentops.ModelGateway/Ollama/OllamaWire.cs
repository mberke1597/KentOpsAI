using System.Text.Json.Serialization;

namespace Kentops.ModelGateway.Ollama;

// Wire DTOs for the Ollama HTTP API (snake_case names are Ollama's, not ours).

public sealed class OllamaChatRequest
{
    [JsonPropertyName("model")]
    public required string Model { get; init; }

    [JsonPropertyName("messages")]
    public required IReadOnlyList<OllamaMessage> Messages { get; init; }

    [JsonPropertyName("stream")]
    public bool Stream { get; init; } = false;

    /// <summary>Either the string "json" or a JSON Schema object.</summary>
    [JsonPropertyName("format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Format { get; init; }

    [JsonPropertyName("options")]
    public required OllamaModelOptions Options { get; init; }
}

public sealed class OllamaModelOptions
{
    /// <summary>Hard token cap. Always set: without it Ollama can generate forever.</summary>
    [JsonPropertyName("num_predict")]
    public required int NumPredict { get; init; }

    [JsonPropertyName("temperature")]
    public required double Temperature { get; init; }
}

public sealed class OllamaMessage
{
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("content")]
    public string? Content { get; init; }
}

public sealed class OllamaChatResponse
{
    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("message")]
    public OllamaMessage? Message { get; init; }

    [JsonPropertyName("prompt_eval_count")]
    public int? PromptEvalCount { get; init; }

    [JsonPropertyName("eval_count")]
    public int? EvalCount { get; init; }

    /// <summary>Nanoseconds.</summary>
    [JsonPropertyName("eval_duration")]
    public long? EvalDuration { get; init; }

    /// <summary>Nanoseconds.</summary>
    [JsonPropertyName("prompt_eval_duration")]
    public long? PromptEvalDuration { get; init; }
}

public sealed class OllamaEmbedRequest
{
    [JsonPropertyName("model")]
    public required string Model { get; init; }

    [JsonPropertyName("input")]
    public required IReadOnlyList<string> Input { get; init; }
}

public sealed class OllamaEmbedResponse
{
    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("embeddings")]
    public List<List<float>>? Embeddings { get; init; }
}

public sealed class OllamaTagsResponse
{
    [JsonPropertyName("models")]
    public List<OllamaTag>? Models { get; init; }
}

public sealed class OllamaTag
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }
}
