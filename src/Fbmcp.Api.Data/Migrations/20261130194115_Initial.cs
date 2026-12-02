using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Pgvector;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,")
                .Annotation("Npgsql:PostgresExtension:vector", ",,");

            migrationBuilder.CreateTable(
                name: "agents",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    display_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    session_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    host = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    fbmcp_version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    native_versions = table.Column<string>(type: "jsonb", nullable: true),
                    workflows = table.Column<List<string>>(type: "text[]", nullable: false),
                    max_concurrent_runs = table.Column<int>(type: "integer", nullable: true),
                    registered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    disabled = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agents", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "embedding_models",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    dimensions = table.Column<int>(type: "integer", nullable: false),
                    file_sha256 = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    activated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_embedding_models", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "embedding_texts",
                columns: table => new
                {
                    id = table.Column<byte[]>(type: "bytea", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    row_count = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_embedding_texts", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "portal_actions",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    user_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    target_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    target_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    data = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_portal_actions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "workflows",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    latest_revision = table.Column<long>(type: "bigint", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_workflows", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "agent_credentials",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    agent_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    token_prefix = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_credentials", x => x.id);
                    table.ForeignKey(
                        name: "fk_agent_credentials_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "audit_chains",
                columns: table => new
                {
                    agent_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    verified_through_seq = table.Column<long>(type: "bigint", nullable: false),
                    last_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    broken_at_seq = table.Column<long>(type: "bigint", nullable: true),
                    broken_reason = table.Column<string>(type: "text", nullable: true),
                    broken_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_chains", x => x.agent_id);
                    table.ForeignKey(
                        name: "fk_audit_chains_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "audit_entries",
                columns: table => new
                {
                    agent_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    raw = table.Column<string>(type: "text", nullable: false),
                    hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    prev_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                    type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: true),
                    actor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_entries", x => new { x.agent_id, x.seq });
                    table.ForeignKey(
                        name: "fk_audit_entries_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "embeddings",
                columns: table => new
                {
                    text_id = table.Column<byte[]>(type: "bytea", nullable: false),
                    model_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    embedding = table.Column<Vector>(type: "vector", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_embeddings", x => new { x.text_id, x.model_id });
                    table.ForeignKey(
                        name: "fk_embeddings_model_id",
                        column: x => x.model_id,
                        principalTable: "embedding_models",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_embeddings_text_id",
                        column: x => x.text_id,
                        principalTable: "embedding_texts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "work_items",
                columns: table => new
                {
                    work_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    workflow_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: true),
                    archives = table.Column<List<string>>(type: "text[]", nullable: false),
                    sets = table.Column<List<string>>(type: "text[]", nullable: false),
                    target_agent_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    requested_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    requested_by_user_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    request_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    offered_to = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    offered_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    claimed_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    lease_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cancel_requested = table.Column<bool>(type: "boolean", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    max_attempts = table.Column<int>(type: "integer", nullable: false),
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: true),
                    result_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    claimed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_work_items", x => x.work_id);
                    table.CheckConstraint("ck_work_items_attempts", "attempts <= max_attempts");
                    table.CheckConstraint("ck_work_items_status", "status IN ('pending', 'claimed', 'finished', 'cancelled', 'abandoned')");
                    table.ForeignKey(
                        name: "fk_work_items_claimed_by",
                        column: x => x.claimed_by,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_work_items_target_agent_id",
                        column: x => x.target_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_work_items_workflow_id",
                        column: x => x.workflow_id,
                        principalTable: "workflows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "workflow_revisions",
                columns: table => new
                {
                    workflow_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    config = table.Column<string>(type: "jsonb", nullable: false),
                    hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    schema_version = table.Column<int>(type: "integer", nullable: true),
                    warnings = table.Column<string>(type: "jsonb", nullable: true),
                    source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    agent_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    updated_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    user_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_workflow_revisions", x => new { x.workflow_id, x.revision });
                    table.ForeignKey(
                        name: "fk_workflow_revisions_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_workflow_revisions_workflow_id",
                        column: x => x.workflow_id,
                        principalTable: "workflows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "runs",
                columns: table => new
                {
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: false),
                    origin = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    work_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    cycle_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    agent_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    workflow_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: true),
                    config_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    row_count = table.Column<long>(type: "bigint", nullable: false),
                    hash_mismatch_count = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    last_seq = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    first_event_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_event_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    result = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_runs", x => x.run_id);
                    table.ForeignKey(
                        name: "fk_runs_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_runs_work_id",
                        column: x => x.work_id,
                        principalTable: "work_items",
                        principalColumn: "work_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ingest_requests",
                columns: table => new
                {
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    request = table.Column<long>(type: "bigint", nullable: false),
                    row_count = table.Column<int>(type: "integer", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ingest_requests", x => new { x.run_id, x.kind, x.request });
                    table.ForeignKey(
                        name: "fk_ingest_requests_run_id",
                        column: x => x.run_id,
                        principalTable: "runs",
                        principalColumn: "run_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql(InitialSql.ReportRows);

            migrationBuilder.CreateTable(
                name: "run_events",
                columns: table => new
                {
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    time = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    data = table.Column<string>(type: "jsonb", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_run_events", x => new { x.run_id, x.seq });
                    table.ForeignKey(
                        name: "fk_run_events_run_id",
                        column: x => x.run_id,
                        principalTable: "runs",
                        principalColumn: "run_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "run_summaries",
                columns: table => new
                {
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: false),
                    group_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    group_values = table.Column<string>(type: "jsonb", nullable: false),
                    terminal = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    workflow = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    workflow_revision = table.Column<long>(type: "bigint", nullable: true),
                    config_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    instance = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    cycle_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    matched = table.Column<long>(type: "bigint", nullable: false),
                    first_ts = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_ts = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_run_summaries", x => new { x.run_id, x.group_key });
                    table.ForeignKey(
                        name: "fk_run_summaries_run_id",
                        column: x => x.run_id,
                        principalTable: "runs",
                        principalColumn: "run_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agent_credentials_agent_id",
                table: "agent_credentials",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "ix_agent_credentials_token_hash",
                table: "agent_credentials",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_audit_entries_agent_id_run_id",
                table: "audit_entries",
                columns: new[] { "agent_id", "run_id" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_entries_agent_id_type_time",
                table: "audit_entries",
                columns: new[] { "agent_id", "type", "time" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_entries_received_at",
                table: "audit_entries",
                column: "received_at");

            migrationBuilder.CreateIndex(
                name: "ix_embedding_texts_created_at",
                table: "embedding_texts",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_embeddings_model_id",
                table: "embeddings",
                column: "model_id");

            migrationBuilder.CreateIndex(
                name: "ix_portal_actions_target_type_target_id",
                table: "portal_actions",
                columns: new[] { "target_type", "target_id" });

            migrationBuilder.CreateIndex(
                name: "ix_portal_actions_time",
                table: "portal_actions",
                column: "time");

            migrationBuilder.CreateIndex(
                name: "ix_report_rows_embedding_text_id",
                table: "report_rows",
                column: "embedding_text_id");

            migrationBuilder.CreateIndex(
                name: "ix_report_rows_run_id",
                table: "report_rows",
                column: "run_id");

            migrationBuilder.CreateIndex(
                name: "ix_run_events_received_at",
                table: "run_events",
                column: "received_at");

            migrationBuilder.CreateIndex(
                name: "ix_run_summaries_config_hash",
                table: "run_summaries",
                column: "config_hash");

            migrationBuilder.CreateIndex(
                name: "ix_run_summaries_received_at",
                table: "run_summaries",
                column: "received_at");

            migrationBuilder.CreateIndex(
                name: "ix_run_summaries_workflow_terminal_first_ts",
                table: "run_summaries",
                columns: new[] { "workflow", "terminal", "first_ts" });

            migrationBuilder.CreateIndex(
                name: "ix_runs_agent_id_created_at",
                table: "runs",
                columns: new[] { "agent_id", "created_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_runs_cycle_id",
                table: "runs",
                column: "cycle_id",
                filter: "cycle_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_runs_origin_created_at",
                table: "runs",
                columns: new[] { "origin", "created_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_runs_work_id",
                table: "runs",
                column: "work_id");

            migrationBuilder.CreateIndex(
                name: "ix_runs_workflow_id_created_at",
                table: "runs",
                columns: new[] { "workflow_id", "created_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_work_items_claimed_by",
                table: "work_items",
                column: "claimed_by");

            migrationBuilder.CreateIndex(
                name: "ix_work_items_lease_expires_at",
                table: "work_items",
                column: "lease_expires_at",
                filter: "status = 'claimed'");

            migrationBuilder.CreateIndex(
                name: "ix_work_items_request_id",
                table: "work_items",
                column: "request_id",
                unique: true,
                filter: "request_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_work_items_status_workflow_id_created_at",
                table: "work_items",
                columns: new[] { "status", "workflow_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_work_items_target_agent_id",
                table: "work_items",
                column: "target_agent_id",
                filter: "target_agent_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_work_items_updated_at",
                table: "work_items",
                column: "updated_at");

            migrationBuilder.CreateIndex(
                name: "ix_work_items_workflow_id",
                table: "work_items",
                column: "workflow_id");

            migrationBuilder.CreateIndex(
                name: "ix_workflow_revisions_agent_id",
                table: "workflow_revisions",
                column: "agent_id");

            AddRawSql(migrationBuilder);
        }

        /// <summary>Kept apart so Up stays the generated code plus two calls.</summary>
        private static void AddRawSql(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(InitialSql.AppendOnly);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_credentials");

            migrationBuilder.DropTable(
                name: "audit_chains");

            migrationBuilder.DropTable(
                name: "audit_entries");

            migrationBuilder.DropTable(
                name: "embeddings");

            migrationBuilder.DropTable(
                name: "ingest_requests");

            migrationBuilder.DropTable(
                name: "portal_actions");

            migrationBuilder.Sql(InitialSql.DropAll);

            migrationBuilder.DropTable(
                name: "run_events");

            migrationBuilder.DropTable(
                name: "run_summaries");

            migrationBuilder.DropTable(
                name: "workflow_revisions");

            migrationBuilder.DropTable(
                name: "embedding_models");

            migrationBuilder.DropTable(
                name: "embedding_texts");

            migrationBuilder.DropTable(
                name: "runs");

            migrationBuilder.DropTable(
                name: "work_items");

            migrationBuilder.DropTable(
                name: "agents");

            migrationBuilder.DropTable(
                name: "workflows");
        }
    }
}
