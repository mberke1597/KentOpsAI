using Kentops.Bff.Domain.Knowledge;
using Microsoft.Extensions.Options;

namespace Kentops.Bff.Services;

/// <summary>Result of a reindex run: the number of chunks that now make up the corpus.</summary>
public sealed record ReindexResult(int Chunks);

/// <summary>
/// Chunks and embeds docs/knowledge (Knowledge:Path): runbooks, alert rules and postmortems. Idempotent: a chunk whose
/// content hash is already stored is not embedded again, and chunks that disappeared from the files are deleted.
/// </summary>
public sealed class KnowledgeIndexer(
    IKnowledgeStore store,
    VerifiedEmbedder embedder,
    IOptions<KnowledgeOptions> knowledge)
{
    public const int EmbedBatchSize = 16;

    private static readonly (string Folder, string SourceType)[] Corpus =
    [
        ("runbooks", KnowledgeSourceTypes.Runbook),
        ("postmortems", KnowledgeSourceTypes.Postmortem),
        ("alert-rules", KnowledgeSourceTypes.AlertRule),
    ];

    public async Task<ReindexResult> ReindexAsync(CancellationToken cancellationToken)
    {
        var root = knowledge.Value.Path;
        if (!Directory.Exists(root))
        {
            throw ApiException.Unprocessable("Knowledge path missing", $"Knowledge:Path '{root}' does not exist.");
        }

        var total = 0;
        foreach (var (folder, sourceType) in Corpus)
        {
            var directory = Path.Combine(root, folder);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            var files = Directory.EnumerateFiles(directory, "*.md", SearchOption.AllDirectories)
                .Where(f => !string.Equals(Path.GetFileName(f), "README.md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal);
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var sourceId = relative[..^Path.GetExtension(relative).Length];
                var text = await File.ReadAllTextAsync(file, cancellationToken);
                var chunks = MarkdownChunker.Chunk(Path.GetFileName(file), text, sourceType);
                var team = MarkdownChunker.TeamOf(Path.GetFileName(file), text);
                total += await IndexSourceAsync(sourceType, sourceId, team, chunks, cancellationToken);
            }
        }
        return new ReindexResult(total);
    }

    private async Task<int> IndexSourceAsync(
        string sourceType,
        string sourceId,
        string? team,
        IReadOnlyList<MarkdownChunk> chunks,
        CancellationToken cancellationToken)
    {
        var keyed = chunks
            .Select(c => (Chunk: c, Hash: MarkdownChunker.ContentHash(sourceType, sourceId, c.Index, c.Text)))
            .ToList();
        var known = (await store.GetHashesAsync(sourceType, sourceId, cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var missing = keyed.Where(k => !known.Contains(k.Hash)).ToList();

        for (var offset = 0; offset < missing.Count; offset += EmbedBatchSize)
        {
            var batch = missing.Skip(offset).Take(EmbedBatchSize).ToList();
            var vectors = await embedder.EmbedAsync(batch.Select(b => b.Chunk.Text).ToList(), cancellationToken);
            var rows = batch.Select((b, i) => new KnowledgeChunk(
                sourceType,
                sourceId,
                null,
                b.Chunk.Index,
                team,
                b.Chunk.Text,
                b.Hash,
                vectors[i],
                b.Chunk.MetadataJson)).ToList();
            await store.InsertAsync(rows, cancellationToken);
        }

        await store.DeleteStaleAsync(sourceType, sourceId, keyed.Select(k => k.Hash).ToList(), cancellationToken);
        return keyed.Count;
    }
}
