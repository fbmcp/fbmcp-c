using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Dedupe : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "snapshot_digests");

            migrationBuilder.DropIndex(
                name: "ix_runs_workflow_id_snapshot",
                table: "runs");

            migrationBuilder.RenameColumn(
                name: "snapshot_at",
                table: "runs",
                newName: "dedupe_at");

            migrationBuilder.RenameColumn(
                name: "snapshot",
                table: "runs",
                newName: "dedupe");

            // Snapshot states do not carry over: no run of the old snapshot workflows is a dedupe run yet.
            migrationBuilder.Sql("UPDATE runs SET dedupe = NULL, dedupe_at = NULL WHERE dedupe IS NOT NULL;");

            migrationBuilder.CreateIndex(
                name: "ix_runs_workflow_id_dedupe",
                table: "runs",
                columns: new[] { "workflow_id", "dedupe" },
                filter: "dedupe IS NOT NULL");

            migrationBuilder.Sql(DedupeSql.Create);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DedupeSql.Drop);

            migrationBuilder.DropIndex(
                name: "ix_runs_workflow_id_dedupe",
                table: "runs");

            migrationBuilder.RenameColumn(
                name: "dedupe_at",
                table: "runs",
                newName: "snapshot_at");

            migrationBuilder.RenameColumn(
                name: "dedupe",
                table: "runs",
                newName: "snapshot");

            migrationBuilder.CreateTable(
                name: "snapshot_digests",
                columns: table => new
                {
                    workflow = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    dimension = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    value = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    measure = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    n = table.Column<long>(type: "bigint", nullable: false),
                    run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: false),
                    sum = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_snapshot_digests", x => new { x.workflow, x.dimension, x.value, x.measure });
                });

            migrationBuilder.CreateIndex(
                name: "ix_runs_workflow_id_snapshot",
                table: "runs",
                columns: new[] { "workflow_id", "snapshot" },
                filter: "snapshot IS NOT NULL");
        }
    }
}
