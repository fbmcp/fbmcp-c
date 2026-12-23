using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class SourceCursors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "source_cursors",
                columns: table => new
                {
                    workflow_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    cursor = table.Column<string>(type: "text", nullable: true),
                    cursor_run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: true),
                    cursor_agent_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lease_agent_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    lease_run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: true),
                    lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_source_cursors", x => x.workflow_id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "source_cursors");
        }
    }
}
