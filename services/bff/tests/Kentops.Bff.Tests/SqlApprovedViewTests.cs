using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Infrastructure.Knowledge;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>
/// SQL-level proof that an unapproved skill card never appears in agent_views.v_approved_knowledge. Needs a database with
/// the BFF migrations applied (`Embedding__Dim` set when they ran): KENTOPS_TEST_PG = its connection string (kentops_bff or
/// a superuser). Optional KENTOPS_TEST_PG_RO = a kentops_agent_ro connection string for the read-only grant checks.
/// Without KENTOPS_TEST_PG the test returns immediately (skipped); CI has no guaranteed Postgres.
/// The whole scenario runs inside a transaction that is rolled back.
/// </summary>
public sealed class SqlApprovedViewTests
{
    private const string ConnectionEnv = "KENTOPS_TEST_PG";
    private const string ReadOnlyEnv = "KENTOPS_TEST_PG_RO";

    [Fact]
    public async Task UnapprovedSkillCards_NeverAppearInApprovedView()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionEnv);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return; // skipped: KENTOPS_TEST_PG is not set
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var dimension = await ColumnDimensionAsync(connection);
        var script = (await File.ReadAllTextAsync(ContractFiles.Path("services", "bff", "tests", "Kentops.Bff.Tests", "Sql", "approved_knowledge_view.sql")))
            .Replace("{{DIM}}", dimension.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        await using var transaction = await connection.BeginTransactionAsync();
        await using (var seed = new NpgsqlCommand(script, connection, transaction))
        {
            await seed.ExecuteNonQueryAsync();
        }

        var visible = new Dictionary<(string Id, int Version), long>();
        foreach (var (id, version) in new[] { ("sql-draft", 1), ("sql-rejected", 1), ("sql-superseded", 1), ("sql-superseded", 2), ("sql-approved", 1) })
        {
            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM agent_views.v_approved_knowledge WHERE source_id = @id AND version = @v", connection, transaction);
            count.Parameters.AddWithValue("id", id);
            count.Parameters.AddWithValue("v", version);
            visible[(id, version)] = (long)(await count.ExecuteScalarAsync())!;
        }

        await transaction.RollbackAsync();

        Assert.Equal(0, visible[("sql-draft", 1)]);
        Assert.Equal(0, visible[("sql-rejected", 1)]);
        Assert.Equal(0, visible[("sql-superseded", 1)]);
        Assert.Equal(1, visible[("sql-superseded", 2)]);
        Assert.Equal(1, visible[("sql-approved", 1)]);
    }

    [Fact]
    public async Task AgentReadOnlyRole_CanReadTheViewButNotTheBaseTables()
    {
        var connectionString = Environment.GetEnvironmentVariable(ReadOnlyEnv);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return; // skipped: KENTOPS_TEST_PG_RO is not set
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using (var view = new NpgsqlCommand("SELECT count(*) FROM agent_views.v_approved_knowledge", connection))
        {
            Assert.NotNull(await view.ExecuteScalarAsync());
        }
        foreach (var table in new[] { "knowledge_chunks", "skill_cards", "skill_card_versions" })
        {
            await using var direct = new NpgsqlCommand($"SELECT count(*) FROM public.{table}", connection);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => direct.ExecuteScalarAsync());
            Assert.Equal("42501", ex.SqlState); // insufficient_privilege
        }
    }

    /// <summary>
    /// The production PostgresKnowledgeStore against the real column: a runbook chunk is found, a skill card chunk without an
    /// approved version is not. Rows are removed at the end (no transaction, the store commits per statement).
    /// </summary>
    [Fact]
    public async Task PostgresKnowledgeStore_FindsRunbooks_AndNeverUnapprovedCards()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionEnv);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return; // skipped: KENTOPS_TEST_PG is not set
        }

        await using (var probe = new NpgsqlConnection(connectionString))
        {
            await probe.OpenAsync();
            var dimension = await ColumnDimensionAsync(probe);
            var options = new DbContextOptionsBuilder<KentOpsDbContext>().UseNpgsql(connectionString).Options;
            await using var db = new KentOpsDbContext(options);
            var store = new PostgresKnowledgeStore(db, new EmbeddingOptions { Dim = dimension });
            var vector = FakeEmbeddingClient.Vector("bağlantı havuzu", dimension);
            const string runbookId = "runbooks/sql-test-runbook";
            const string cardId = "sql-test-unapproved-card";

            try
            {
                await store.InsertAsync(
                [
                    new KnowledgeChunk(KnowledgeSourceTypes.Runbook, runbookId, null, 0, "odeme", "runbook metni", "sql-test-hash-1", vector, "{}"),
                    new KnowledgeChunk(KnowledgeSourceTypes.SkillCard, cardId, 1, 0, "odeme", "taslak kart", "sql-test-hash-2", vector, "{}"),
                ], CancellationToken.None);

                Assert.Equal(dimension, await store.GetVectorDimensionAsync(CancellationToken.None));
                Assert.Contains("sql-test-hash-1", await store.GetHashesAsync(KnowledgeSourceTypes.Runbook, runbookId, CancellationToken.None));

                var hits = await store.SearchAsync(vector, new KnowledgeSearchFilter(Limit: 10), CancellationToken.None);
                Assert.Contains(hits, h => h.SourceId == runbookId);
                Assert.DoesNotContain(hits, h => h.SourceId == cardId);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync(
                    "DELETE FROM knowledge_chunks WHERE source_id IN ({0}, {1})", runbookId, cardId);
            }
        }
    }

    private static async Task<int> ColumnDimensionAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            "SELECT format_type(a.atttypid, a.atttypmod) FROM pg_attribute a "
            + "WHERE a.attrelid = 'knowledge_chunks'::regclass AND a.attname = 'embedding' AND NOT a.attisdropped",
            connection);
        var typeName = (string)(await command.ExecuteScalarAsync())!;
        return int.Parse(typeName.Replace("vector(", string.Empty, StringComparison.Ordinal).TrimEnd(')'),
            System.Globalization.CultureInfo.InvariantCulture);
    }
}
