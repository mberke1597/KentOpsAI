using System.Data;
using System.Data.Common;
using System.Globalization;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Infrastructure.Knowledge;

/// <summary>
/// pgvector implementation of <see cref="IKnowledgeStore"/>. Plain SQL over the EF connection (no EF translation):
/// vectors go as a text literal cast to vector. Reads go through agent_views.v_approved_knowledge, so an unapproved
/// skill card cannot be returned even if a stale chunk row exists.
/// </summary>
public sealed class PostgresKnowledgeStore(KentOpsDbContext db, EmbeddingOptions embedding) : IKnowledgeStore
{
    private const string ApprovedView = "agent_views.v_approved_knowledge";
    private int? _columnDimension;

    /// <summary>Column dimension, checked against Embedding:Dim once per store instance (the store is scoped).</summary>
    public async Task<int> GetVectorDimensionAsync(CancellationToken cancellationToken)
    {
        if (_columnDimension is { } known)
        {
            return known;
        }

        await using var command = await CommandAsync(
            "SELECT format_type(a.atttypid, a.atttypmod) FROM pg_attribute a "
            + "WHERE a.attrelid = 'knowledge_chunks'::regclass AND a.attname = 'embedding' AND NOT a.attisdropped",
            cancellationToken);
        var typeName = (await command.ExecuteScalarAsync(cancellationToken)) as string
            ?? throw new InvalidOperationException("knowledge_chunks.embedding does not exist. Run the BFF migrations first.");

        // format_type prints "vector(768)".
        var open = typeName.IndexOf('(', StringComparison.Ordinal);
        var close = typeName.IndexOf(')', StringComparison.Ordinal);
        if (open < 0 || close <= open
            || !int.TryParse(typeName.AsSpan(open + 1, close - open - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var dimension))
        {
            throw new InvalidOperationException($"knowledge_chunks.embedding has an unexpected type: {typeName}.");
        }

        _columnDimension = dimension;
        return dimension;
    }

    public async Task<IReadOnlyList<string>> GetHashesAsync(string sourceType, string sourceId, CancellationToken cancellationToken)
    {
        await using var command = await CommandAsync(
            "SELECT content_hash FROM knowledge_chunks WHERE source_type = @sourceType AND source_id = @sourceId",
            cancellationToken,
            ("sourceType", sourceType),
            ("sourceId", sourceId));
        var hashes = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            hashes.Add(reader.GetString(0));
        }
        return hashes;
    }

    public async Task InsertAsync(IReadOnlyList<KnowledgeChunk> chunks, CancellationToken cancellationToken)
    {
        if (chunks.Count == 0)
        {
            return;
        }

        var dimension = await VerifiedDimensionAsync(cancellationToken);
        foreach (var chunk in chunks)
        {
            if (chunk.Embedding.Length != dimension)
            {
                throw new KnowledgeDimensionMismatchException(
                    $"Chunk embedding has {chunk.Embedding.Length} dimensions, the column is vector({dimension}).");
            }

            await using var command = await CommandAsync(
                "INSERT INTO knowledge_chunks (source_type, source_id, version, chunk_index, team, text, content_hash, embedding, metadata, created_at) "
                + "VALUES (@sourceType, @sourceId, @version, @chunkIndex, @team, @text, @hash, CAST(@embedding AS vector), CAST(@metadata AS jsonb), now()) "
                + "ON CONFLICT (source_type, source_id, content_hash) DO NOTHING",
                cancellationToken,
                ("sourceType", chunk.SourceType),
                ("sourceId", chunk.SourceId),
                ("version", chunk.Version),
                ("chunkIndex", chunk.ChunkIndex),
                ("team", chunk.Team),
                ("text", chunk.Text),
                ("hash", chunk.ContentHash),
                ("embedding", VectorLiteral(chunk.Embedding)),
                ("metadata", chunk.MetadataJson));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task DeleteStaleAsync(string sourceType, string sourceId, IReadOnlyCollection<string> keepHashes, CancellationToken cancellationToken)
    {
        await using var command = await CommandAsync(
            "DELETE FROM knowledge_chunks WHERE source_type = @sourceType AND source_id = @sourceId "
            + "AND NOT (content_hash = ANY(@keep))",
            cancellationToken,
            ("sourceType", sourceType),
            ("sourceId", sourceId),
            ("keep", keepHashes.ToArray()));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteSourceAsync(string sourceType, string sourceId, CancellationToken cancellationToken)
    {
        await using var command = await CommandAsync(
            "DELETE FROM knowledge_chunks WHERE source_type = @sourceType AND source_id = @sourceId",
            cancellationToken,
            ("sourceType", sourceType),
            ("sourceId", sourceId));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeHit>> SearchAsync(float[] query, KnowledgeSearchFilter filter, CancellationToken cancellationToken)
    {
        var dimension = await VerifiedDimensionAsync(cancellationToken);
        if (query.Length != dimension)
        {
            throw new KnowledgeDimensionMismatchException(
                $"Query embedding has {query.Length} dimensions, the column is vector({dimension}).");
        }

        var parameters = new List<(string, object?)> { ("query", VectorLiteral(query)), ("limit", Math.Clamp(filter.Limit, 1, 50)) };
        var where = new List<string>();
        if (!string.IsNullOrWhiteSpace(filter.Team))
        {
            where.Add("team = @team");
            parameters.Add(("team", filter.Team));
        }
        if (filter.SourceTypes is { Count: > 0 })
        {
            where.Add("source_type = ANY(@sourceTypes)");
            parameters.Add(("sourceTypes", filter.SourceTypes.ToArray()));
        }
        var whereSql = where.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", where);

        await using var command = await CommandAsync(
            "SELECT source_type, source_id, version, team, text, metadata::text, "
            + "1 - (embedding <=> CAST(@query AS vector)) AS score "
            + $"FROM {ApprovedView} {whereSql} "
            + "ORDER BY embedding <=> CAST(@query AS vector) LIMIT @limit",
            cancellationToken,
            parameters.ToArray());

        var hits = new List<KnowledgeHit>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            hits.Add(new KnowledgeHit(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetDouble(6),
                reader.GetString(5)));
        }
        return hits;
    }

    /// <summary>Column dimension, which must equal the configured Embedding:Dim (fails loudly otherwise).</summary>
    private async Task<int> VerifiedDimensionAsync(CancellationToken cancellationToken)
    {
        var configured = EmbeddingDimensions.Require(embedding);
        var column = await GetVectorDimensionAsync(cancellationToken);
        if (column != configured)
        {
            throw new KnowledgeDimensionMismatchException(
                $"knowledge_chunks.embedding is vector({column}), but Embedding:Dim is {configured}. Re-run the migration on a fresh database.");
        }
        return column;
    }

    /// <summary>pgvector text form: "[0.1,-0.2,...]" with invariant culture and round-trip precision.</summary>
    public static string VectorLiteral(IEnumerable<float> values) =>
        "[" + string.Join(',', values.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "]";

    private async Task<DbCommand> CommandAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await db.Database.OpenConnectionAsync(cancellationToken);
        }

        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return command;
    }
}
