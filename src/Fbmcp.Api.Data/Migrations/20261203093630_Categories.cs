// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <summary>run_categories: per-category matched-row counts (docs/features/categories.md).</summary>
    public partial class Categories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "run_categories",
                columns: table => new
                {
                    run_id = table.Column<string>(type: "character(26)", fixedLength: true, maxLength: 26, nullable: false),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    value = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    day = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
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
                    table.PrimaryKey("pk_run_categories", x => new { x.run_id, x.name, x.value, x.day });
                    table.ForeignKey(
                        name: "fk_run_categories_run_id",
                        column: x => x.run_id,
                        principalTable: "runs",
                        principalColumn: "run_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_run_categories_received_at",
                table: "run_categories",
                column: "received_at");

            migrationBuilder.CreateIndex(
                name: "ix_run_categories_workflow_day",
                table: "run_categories",
                columns: new[] { "workflow", "day" });

            migrationBuilder.CreateIndex(
                name: "ix_run_categories_workflow_name_matched",
                table: "run_categories",
                columns: new[] { "workflow", "name", "matched" },
                descending: new[] { false, false, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "run_categories");
        }
    }
}
