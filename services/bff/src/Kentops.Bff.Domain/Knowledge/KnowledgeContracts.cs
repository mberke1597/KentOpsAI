namespace Kentops.Bff.Domain.Knowledge;

/// <summary>Values of knowledge_chunks.source_type (the view and the search filter use the same strings).</summary>
public static class KnowledgeSourceTypes
{
    public const string Runbook = "runbook";
    public const string Postmortem = "postmortem";
    public const string AlertRule = "alert_rule";
    public const string SkillCard = "skill_card";
}

/// <summary>One embedded chunk ready for storage. <see cref="ContentHash"/> is the idempotency key with the source.</summary>
public sealed record KnowledgeChunk(
    string SourceType,
    string SourceId,
    int? Version,
    int ChunkIndex,
    string? Team,
    string Text,
    string ContentHash,
    float[] Embedding,
    string MetadataJson);

/// <summary>A similarity search result. Only rows of v_approved_knowledge are ever returned.</summary>
public sealed record KnowledgeHit(
    string SourceType,
    string SourceId,
    int? Version,
    string? Team,
    string Text,
    double Score,
    string MetadataJson);

/// <summary>Optional filters for a similarity search. Null means no filter.</summary>
public sealed record KnowledgeSearchFilter(string? Team = null, IReadOnlyList<string>? SourceTypes = null, int Limit = 5);

/// <summary>
/// Vector store for approved knowledge. Implementations: PostgresKnowledgeStore (pgvector, reads v_approved_knowledge)
/// and the in-memory fake used by tests. Writes go to knowledge_chunks; reads never touch unapproved skill cards.
/// </summary>
public interface IKnowledgeStore
{
    /// <summary>The vector dimension of the knowledge_chunks.embedding column.</summary>
    Task<int> GetVectorDimensionAsync(CancellationToken cancellationToken);

    /// <summary>Content hashes already stored for one source (used to skip re-embedding unchanged chunks).</summary>
    Task<IReadOnlyList<string>> GetHashesAsync(string sourceType, string sourceId, CancellationToken cancellationToken);

    /// <summary>Inserts chunks; a chunk whose (source_type, source_id, content_hash) exists is left as it is.</summary>
    Task InsertAsync(IReadOnlyList<KnowledgeChunk> chunks, CancellationToken cancellationToken);

    /// <summary>Deletes chunks of one source whose hash is not in <paramref name="keepHashes"/> (all of them when empty).</summary>
    Task DeleteStaleAsync(string sourceType, string sourceId, IReadOnlyCollection<string> keepHashes, CancellationToken cancellationToken);

    /// <summary>Deletes every chunk of one source (used when a skill card is approved or superseded).</summary>
    Task DeleteSourceAsync(string sourceType, string sourceId, CancellationToken cancellationToken);

    /// <summary>Cosine similarity search over approved knowledge (v_approved_knowledge).</summary>
    Task<IReadOnlyList<KnowledgeHit>> SearchAsync(float[] query, KnowledgeSearchFilter filter, CancellationToken cancellationToken);
}

/// <summary>Result of POST /v1/embed: the model, its output dimension and one vector per input text.</summary>
public sealed record EmbeddingBatch(string Model, int Dim, IReadOnlyList<float[]> Vectors);

/// <summary>Embeddings through the model gateway only (never a direct Ollama or external call).</summary>
public interface IEmbeddingClient
{
    Task<EmbeddingBatch> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}

/// <summary>Embedding:Dim, bound from env Embedding__Dim (ConfigMap kentops-embedding, key EMBED_DIM). 0 means unset.</summary>
public sealed class EmbeddingOptions
{
    public const string SectionName = "Embedding";

    public int Dim { get; set; }
}

/// <summary>Knowledge:Path, the folder with the markdown corpus (default /app/knowledge in the image).</summary>
public sealed class KnowledgeOptions
{
    public const string SectionName = "Knowledge";

    public string Path { get; set; } = "/app/knowledge";
}

/// <summary>ModelGateway:Url, default http://model-gateway.kentops.svc:8080.</summary>
public sealed class ModelGatewayOptions
{
    public const string SectionName = "ModelGateway";

    public string Url { get; set; } = "http://model-gateway.kentops.svc:8080";
}

/// <summary>Raised when the gateway, the column and the configuration disagree on the embedding dimension.</summary>
public sealed class KnowledgeDimensionMismatchException(string message) : Exception(message);

public static class EmbeddingDimensions
{
    /// <summary>Returns Embedding:Dim or fails with the configuration name to set.</summary>
    public static int Require(EmbeddingOptions options) =>
        options.Dim > 0
            ? options.Dim
            : throw new InvalidOperationException(
                "Embedding:Dim is not set. Set env Embedding__Dim (ConfigMap kentops-embedding, key EMBED_DIM).");

    /// <summary>
    /// Verifies the three sources of truth agree: configuration, the column of knowledge_chunks and every returned vector.
    /// </summary>
    public static void Verify(int configured, int columnDim, EmbeddingBatch batch)
    {
        if (batch.Dim != configured)
        {
            throw new KnowledgeDimensionMismatchException(
                $"Model gateway returned dim {batch.Dim}, but Embedding:Dim is {configured}.");
        }
        if (columnDim != configured)
        {
            throw new KnowledgeDimensionMismatchException(
                $"knowledge_chunks.embedding is vector({columnDim}), but Embedding:Dim is {configured}. Re-run the migration on a fresh database.");
        }
        if (batch.Vectors.Any(v => v.Length != configured))
        {
            throw new KnowledgeDimensionMismatchException("A returned vector does not have the configured dimension.");
        }
    }
}
