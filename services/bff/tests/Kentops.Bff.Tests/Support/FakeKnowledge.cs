using System.Security.Cryptography;
using System.Text;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Services;

namespace Kentops.Bff.Tests.Support;

/// <summary>
/// In-memory knowledge store. Search mirrors v_approved_knowledge: a skill card chunk is returned only while
/// <see cref="ApprovedSkillCardVersion"/> says its version is approved (BffFactory wires it to the EF store).
/// </summary>
public sealed class FakeKnowledgeStore : IKnowledgeStore
{
    private readonly List<KnowledgeChunk> _rows = new();
    private readonly object _gate = new();

    public int Dimension { get; set; } = 8;

    /// <summary>Stands in for the join of v_approved_knowledge on skill_card_versions.status = 'approved'.</summary>
    public Func<string, int, Task<bool>> ApprovedSkillCardVersion { get; set; } = (_, _) => Task.FromResult(false);

    public IReadOnlyList<KnowledgeChunk> All
    {
        get
        {
            lock (_gate)
            {
                return _rows.ToList();
            }
        }
    }

    public Task<int> GetVectorDimensionAsync(CancellationToken cancellationToken) => Task.FromResult(Dimension);

    public Task<IReadOnlyList<string>> GetHashesAsync(string sourceType, string sourceId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<string> hashes = _rows
                .Where(r => r.SourceType == sourceType && r.SourceId == sourceId)
                .Select(r => r.ContentHash)
                .ToList();
            return Task.FromResult(hashes);
        }
    }

    public Task InsertAsync(IReadOnlyList<KnowledgeChunk> chunks, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            foreach (var chunk in chunks)
            {
                if (chunk.Embedding.Length != Dimension)
                {
                    throw new InvalidOperationException($"Fake store expects {Dimension} dimensions.");
                }
                // Same rule as the unique index ux_knowledge_chunks_source_hash: ON CONFLICT DO NOTHING.
                if (!_rows.Any(r => r.SourceType == chunk.SourceType && r.SourceId == chunk.SourceId && r.ContentHash == chunk.ContentHash))
                {
                    _rows.Add(chunk);
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task DeleteStaleAsync(string sourceType, string sourceId, IReadOnlyCollection<string> keepHashes, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _rows.RemoveAll(r => r.SourceType == sourceType && r.SourceId == sourceId && !keepHashes.Contains(r.ContentHash));
        }
        return Task.CompletedTask;
    }

    public Task DeleteSourceAsync(string sourceType, string sourceId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _rows.RemoveAll(r => r.SourceType == sourceType && r.SourceId == sourceId);
        }
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<KnowledgeHit>> SearchAsync(float[] query, KnowledgeSearchFilter filter, CancellationToken cancellationToken)
    {
        List<KnowledgeChunk> candidates;
        lock (_gate)
        {
            candidates = _rows.ToList();
        }

        var visible = new List<KnowledgeChunk>();
        foreach (var row in candidates)
        {
            if (row.SourceType == KnowledgeSourceTypes.SkillCard && !await ApprovedSkillCardVersion(row.SourceId, row.Version ?? 0))
            {
                continue;
            }
            visible.Add(row);
        }

        return visible
            .Where(r => filter.Team is null || r.Team == filter.Team)
            .Where(r => filter.SourceTypes is null || filter.SourceTypes.Contains(r.SourceType))
            .Select(r => new KnowledgeHit(r.SourceType, r.SourceId, r.Version, r.Team, r.Text, Cosine(query, r.Embedding), r.MetadataJson))
            .OrderByDescending(h => h.Score)
            .Take(Math.Clamp(filter.Limit, 1, 50))
            .ToList();
    }

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}

/// <summary>
/// Deterministic embeddings: the same text always gives the same unit vector. Records every call so tests can prove
/// that unchanged chunks are not embedded again.
/// </summary>
public sealed class FakeEmbeddingClient : IEmbeddingClient
{
    public int Dimension { get; set; } = 8;

    /// <summary>When true the call fails the way an unreachable gateway does.</summary>
    public bool Failing { get; set; }

    public List<IReadOnlyList<string>> Calls { get; } = new();

    public int TextsEmbedded => Calls.Sum(c => c.Count);

    public Task<EmbeddingBatch> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        if (Failing)
        {
            throw new ApiException(503, "Model gateway unavailable");
        }
        Calls.Add(texts.ToList());
        var vectors = texts.Select(t => Vector(t, Dimension)).ToList();
        return Task.FromResult(new EmbeddingBatch("fake-embed", Dimension, vectors));
    }

    public static float[] Vector(string text, int dimension)
    {
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        var values = new float[dimension];
        for (var i = 0; i < dimension; i++)
        {
            values[i] = (seed[i % seed.Length] - 127.5f) / 127.5f + (i == 0 ? 0.01f : 0f);
        }
        var norm = (float)Math.Sqrt(values.Sum(v => v * v));
        return values.Select(v => v / norm).ToArray();
    }
}
