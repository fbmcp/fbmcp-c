using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class TracingAndTopology : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "topology_edges",
                columns: table => new
                {
                    id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: false),
                    workspace = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    source_node = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    source_kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    target_node = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    target_kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    relation = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    origin = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    call_count = table.Column<long>(type: "bigint", nullable: false),
                    error_count = table.Column<long>(type: "bigint", nullable: false),
                    p95_ms = table.Column<double>(type: "double precision", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_topology_edges", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "trace_spans",
                columns: table => new
                {
                    span_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    trace_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    parent_span_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    workspace = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    service = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    operation = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    status_message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    duration_ms = table.Column<double>(type: "double precision", nullable: false),
                    entity = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    attributes = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_trace_spans", x => x.span_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_topology_edges_workspace_source_node_target_node_relation",
                table: "topology_edges",
                columns: new[] { "workspace", "source_node", "target_node", "relation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_trace_spans_trace_id_started_at",
                table: "trace_spans",
                columns: new[] { "trace_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "ix_trace_spans_workspace_service_started_at",
                table: "trace_spans",
                columns: new[] { "workspace", "service", "started_at" });

            migrationBuilder.CreateIndex(
                name: "ix_trace_spans_workspace_started_at",
                table: "trace_spans",
                columns: new[] { "workspace", "started_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "topology_edges");

            migrationBuilder.DropTable(
                name: "trace_spans");
        }
    }
}
