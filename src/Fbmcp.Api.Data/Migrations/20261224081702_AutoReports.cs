using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AutoReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ai_attempts",
                table: "report_documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ai_note",
                table: "report_documents",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ai_state",
                table: "report_documents",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "cadence",
                table: "report_documents",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "newer_data",
                table: "report_documents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "no_data",
                table: "report_documents",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "produced_at",
                table: "report_documents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "workflows",
                table: "report_documents",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "workspace",
                table: "report_documents",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "report_schedules",
                columns: table => new
                {
                    preset = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    workspace = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    cadence = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    use_ai = table.Column<bool>(type: "boolean", nullable: false),
                    last_from = table.Column<DateOnly>(type: "date", nullable: true),
                    last_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_no_data = table.Column<bool>(type: "boolean", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_report_schedules", x => new { x.preset, x.workspace, x.cadence });
                });

            migrationBuilder.CreateIndex(
                name: "ix_report_documents_preset_workspace_cadence_from",
                table: "report_documents",
                columns: new[] { "preset", "workspace", "cadence", "from" },
                unique: true,
                filter: "cadence IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "report_schedules");

            migrationBuilder.DropIndex(
                name: "ix_report_documents_preset_workspace_cadence_from",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "ai_attempts",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "ai_note",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "ai_state",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "cadence",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "newer_data",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "no_data",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "produced_at",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "workflows",
                table: "report_documents");

            migrationBuilder.DropColumn(
                name: "workspace",
                table: "report_documents");
        }
    }
}
