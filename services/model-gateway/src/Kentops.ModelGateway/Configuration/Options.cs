using System.ComponentModel.DataAnnotations;

namespace Kentops.ModelGateway.Configuration;

/// <summary>Ollama connection settings. The Ollama URL and model names live only in configuration.</summary>
public sealed class OllamaOptions
{
    public const string Section = "Ollama";

    [Required, Url]
    public string BaseUrl { get; set; } = "http://ollama.kentops-ai.svc:11434";

    /// <summary>Chat model name, e.g. qwen2.5:3b (dev) or qwen2.5:7b (demo). Set by the deployment, never in code.</summary>
    [Required]
    public string ChatModel { get; set; } = "";

    /// <summary>Embedding model name, e.g. nomic-embed-text (dev) or bge-m3 (demo).</summary>
    [Required]
    public string EmbedModel { get; set; } = "";

    [Range(1, 900)]
    public int RequestTimeoutSeconds { get; set; } = 120;
}

/// <summary>Token caps, concurrency limit and queue wait of the gateway.</summary>
public sealed class GatewayOptions
{
    public const string Section = "Gateway";

    /// <summary>Used when a request omits maxTokens. Every Ollama call carries num_predict.</summary>
    [Range(1, 100_000)]
    public int DefaultMaxTokens { get; set; } = 512;

    /// <summary>Upper bound; larger maxTokens values are clamped to this.</summary>
    [Range(1, 100_000)]
    public int MaxTokens { get; set; } = 1024;

    /// <summary>Maximum concurrent Ollama calls (plan: aligned with OLLAMA_NUM_PARALLEL).</summary>
    [Range(1, 64)]
    public int MaxConcurrency { get; set; } = 2;

    /// <summary>How long a request may wait for a free slot before it is rejected with 429.</summary>
    [Range(0, 3600)]
    public int QueueWaitSeconds { get; set; } = 30;
}

/// <summary>Location of the shared PII pattern file (second masking pass).</summary>
public sealed class PiiOptions
{
    public const string Section = "Pii";

    [Required]
    public string PatternsPath { get; set; } = "/app/contracts/pii-patterns.yaml";
}
