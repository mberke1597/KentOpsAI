using System;
using System.Globalization;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kentops.Bff.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class KnowledgeBase : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // pgvector, knowledge_chunks and the approved view first: the view reads skill_card_versions (created below).
            migrationBuilder.Sql(KnowledgeSql.CreateKnowledge(EmbeddingDimension()));

            migrationBuilder.CreateTable(
                name: "skill_cards",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    latest_version = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    team = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    service_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    source_incident_id = table.Column<Guid>(type: "uuid", nullable: true),
                    approved_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_skill_cards", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "skill_card_versions",
                columns: table => new
                {
                    card_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    body = table.Column<string>(type: "jsonb", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_skill_card_versions", x => new { x.card_id, x.version });
                    table.ForeignKey(
                        name: "FK_skill_card_versions_skill_cards_card_id",
                        column: x => x.card_id,
                        principalTable: "skill_cards",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_skill_cards_status",
                table: "skill_cards",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "IX_skill_cards_team",
                table: "skill_cards",
                column: "team");

            migrationBuilder.Sql(KnowledgeSql.CreateApprovedView);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(KnowledgeSql.DropKnowledge);

            migrationBuilder.DropTable(
                name: "skill_card_versions");

            migrationBuilder.DropTable(
                name: "skill_cards");
        }

        /// <summary>
        /// Embedding dimension from env Embedding__Dim (ConfigMap kentops-embedding, EMBED_DIM). Never hard-coded:
        /// unset is an error outside Development, where 768 (the dev profile) is the only default.
        /// </summary>
        internal static int EmbeddingDimension()
        {
            var raw = Environment.GetEnvironmentVariable("Embedding__Dim");
            if (string.IsNullOrWhiteSpace(raw))
            {
                var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production";
                if (string.Equals(environment, "Development", StringComparison.OrdinalIgnoreCase))
                {
                    return 768;
                }
                throw new InvalidOperationException(
                    "Embedding__Dim is not set. The migration needs the embedding dimension (ConfigMap kentops-embedding, key EMBED_DIM).");
            }

            // pgvector HNSW indexes accept at most 2000 dimensions.
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var dimension) || dimension is < 1 or > 2000)
            {
                throw new InvalidOperationException($"Embedding__Dim must be an integer between 1 and 2000, got '{raw}'.");
            }
            return dimension;
        }
    }
}

/// <summary>
/// Raw SQL of the knowledge base. Kept beside the migration so the dimension is substituted in one place; the dimension
/// is validated as an integer before it reaches the SQL text.
/// </summary>
internal static class KnowledgeSql
{
    public static string CreateKnowledge(int dimension) => $@"
DO $do$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'vector') THEN
    CREATE EXTENSION vector;
  END IF;
END $do$;

CREATE TABLE IF NOT EXISTS knowledge_chunks (
  id           uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  source_type  text NOT NULL CHECK (source_type IN ('runbook', 'postmortem', 'alert_rule', 'skill_card')),
  source_id    text NOT NULL,
  version      integer NULL,
  chunk_index  integer NOT NULL,
  team         text NULL,
  text         text NOT NULL,
  content_hash text NOT NULL,
  embedding    vector({dimension}) NOT NULL,
  metadata     jsonb NOT NULL DEFAULT '{{}}'::jsonb,
  created_at   timestamptz NOT NULL DEFAULT now()
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_knowledge_chunks_source_hash ON knowledge_chunks (source_type, source_id, content_hash);
CREATE INDEX IF NOT EXISTS ix_knowledge_chunks_team ON knowledge_chunks (team);
CREATE INDEX IF NOT EXISTS ix_knowledge_chunks_embedding_hnsw ON knowledge_chunks USING hnsw (embedding vector_cosine_ops);

";

    /// <summary>The approved view. Created after skill_card_versions exists (a view needs its tables).</summary>
    public const string CreateApprovedView = @"
-- The only approved knowledge the agents may read. Skill cards qualify only while their own version row is approved;
-- a superseded or rejected version drops out even if a chunk row is still there.
CREATE SCHEMA IF NOT EXISTS agent_views;

CREATE OR REPLACE VIEW agent_views.v_approved_knowledge AS
SELECT c.id, c.source_type, c.source_id, c.version, c.team, c.text, c.embedding, c.metadata, c.created_at
FROM knowledge_chunks c
WHERE c.source_type IN ('runbook', 'postmortem', 'alert_rule')
UNION ALL
SELECT c.id, c.source_type, c.source_id, c.version, c.team, c.text, c.embedding, c.metadata, c.created_at
FROM knowledge_chunks c
JOIN skill_card_versions v ON v.card_id = c.source_id AND v.version = c.version
WHERE c.source_type = 'skill_card' AND v.status = 'approved';

-- Guarded: the kentops_agent_ro role exists only where infra/platform/postgres created it.
DO $do$ BEGIN
  IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'kentops_agent_ro') THEN
    GRANT USAGE ON SCHEMA agent_views TO kentops_agent_ro;
    GRANT SELECT ON agent_views.v_approved_knowledge TO kentops_agent_ro;
    REVOKE ALL ON knowledge_chunks FROM kentops_agent_ro;
  END IF;
END $do$;

";

    public const string DropKnowledge = @"
DROP VIEW IF EXISTS agent_views.v_approved_knowledge;
DROP TABLE IF EXISTS knowledge_chunks;
";
}
