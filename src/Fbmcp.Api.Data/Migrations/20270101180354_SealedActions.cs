// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class SealedActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "data_hash",
                table: "portal_actions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "data_salt",
                table: "portal_actions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "previous",
                table: "portal_actions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "seal",
                table: "portal_actions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "seq",
                table: "portal_actions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "who_hash",
                table: "portal_actions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "who_salt",
                table: "portal_actions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "portal_action_chain",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    seal = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    deleted_through = table.Column<long>(type: "bigint", nullable: false),
                    deleted_seal = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_portal_action_chain", x => x.id);
                    table.CheckConstraint("ck_portal_action_chain_one", "id = 1");
                });

            migrationBuilder.InsertData(
                table: "portal_action_chain",
                columns: new[] { "id", "deleted_seal", "deleted_through", "seal", "seq" },
                values: new object[] { 1, null, 0L, "0000000000000000000000000000000000000000000000000000000000000000", 0L });

            migrationBuilder.CreateIndex(
                name: "ix_portal_actions_seq",
                table: "portal_actions",
                column: "seq",
                unique: true);

            // The salt goes with the name: without it nobody can try names on the fingerprint that the seal is made of.
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION fbmcpc_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' AND current_setting('fbmcpc.retention', true) = 'on' THEN
                        RETURN OLD;
                    END IF;
                    IF TG_OP = 'UPDATE' AND TG_TABLE_NAME = 'portal_actions' AND current_setting('fbmcpc.forget', true) = 'on' THEN
                        IF NEW.user_id IS DISTINCT FROM OLD.user_id THEN
                            NEW.who_salt := NULL;
                        END IF;
                        IF NEW.data IS DISTINCT FROM OLD.data THEN
                            NEW.data_salt := NULL;
                        END IF;
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION '% is append-only (% refused)', TG_TABLE_NAME, TG_OP;
                END;
                $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION fbmcpc_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' AND current_setting('fbmcpc.retention', true) = 'on' THEN
                        RETURN OLD;
                    END IF;
                    IF TG_OP = 'UPDATE' AND TG_TABLE_NAME = 'portal_actions' AND current_setting('fbmcpc.forget', true) = 'on' THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION '% is append-only (% refused)', TG_TABLE_NAME, TG_OP;
                END;
                $$;
                """);

            migrationBuilder.DropTable(
                name: "portal_action_chain");

            migrationBuilder.DropIndex(
                name: "ix_portal_actions_seq",
                table: "portal_actions");

            migrationBuilder.DropColumn(
                name: "data_hash",
                table: "portal_actions");

            migrationBuilder.DropColumn(
                name: "data_salt",
                table: "portal_actions");

            migrationBuilder.DropColumn(
                name: "previous",
                table: "portal_actions");

            migrationBuilder.DropColumn(
                name: "seal",
                table: "portal_actions");

            migrationBuilder.DropColumn(
                name: "seq",
                table: "portal_actions");

            migrationBuilder.DropColumn(
                name: "who_hash",
                table: "portal_actions");

            migrationBuilder.DropColumn(
                name: "who_salt",
                table: "portal_actions");
        }
    }
}
