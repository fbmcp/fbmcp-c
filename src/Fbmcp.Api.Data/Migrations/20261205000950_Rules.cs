// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <summary>
    /// Business rules (docs/features/rules.md): run_rule_summaries, rule_rollup_1m, and a rule column on the segment
    /// and row rollup tables.
    /// </summary>
    public partial class Rules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RulesSql.Create);

            migrationBuilder.CreateTable(
                name: "run_rule_summaries",
                columns: table => new
                {
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: false),
                    rule = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    terminal = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    day = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    workflow = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    workflow_revision = table.Column<long>(type: "bigint", nullable: true),
                    config_hash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    instance = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    cycle_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    count = table.Column<long>(type: "bigint", nullable: false),
                    dur_count = table.Column<long>(type: "bigint", nullable: false),
                    dur_sum_ms = table.Column<long>(type: "bigint", nullable: false),
                    dur_min_ms = table.Column<long>(type: "bigint", nullable: true),
                    dur_max_ms = table.Column<long>(type: "bigint", nullable: true),
                    sketch = table.Column<string>(type: "jsonb", nullable: true),
                    first_ts = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_ts = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_run_rule_summaries", x => new { x.run_id, x.rule, x.outcome, x.terminal, x.day });
                    table.ForeignKey(
                        name: "fk_run_rule_summaries_run_id",
                        column: x => x.run_id,
                        principalTable: "runs",
                        principalColumn: "run_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_run_rule_summaries_received_at",
                table: "run_rule_summaries",
                column: "received_at");

            migrationBuilder.CreateIndex(
                name: "ix_run_rule_summaries_workflow_rule_day",
                table: "run_rule_summaries",
                columns: new[] { "workflow", "rule", "day" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RulesSql.Drop);

            migrationBuilder.DropTable(
                name: "run_rule_summaries");
        }
    }
}
