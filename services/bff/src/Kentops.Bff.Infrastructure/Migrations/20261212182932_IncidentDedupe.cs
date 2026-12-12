using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kentops.Bff.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class IncidentDedupe : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "dedupe_key",
                table: "incidents",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_incidents_dedupe_key",
                table: "incidents",
                column: "dedupe_key",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_incidents_dedupe_key",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "dedupe_key",
                table: "incidents");
        }
    }
}
