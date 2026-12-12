using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kentops.Bff.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FixPrMergeInfo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "approver",
                table: "fix_prs",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "merged_at",
                table: "fix_prs",
                type: "timestamp with time zone",
                nullable: true);

            // Rows merged before this migration only have updated_at (set at merge time and not touched afterwards).
            migrationBuilder.Sql("UPDATE fix_prs SET merged_at = updated_at WHERE status = 'merged' AND merged_at IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "approver",
                table: "fix_prs");

            migrationBuilder.DropColumn(
                name: "merged_at",
                table: "fix_prs");
        }
    }
}
