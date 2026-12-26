using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Homes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "home_listings",
                columns: table => new
                {
                    number = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    workflow = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    listing_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    market = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    first_day = table.Column<DateOnly>(type: "date", nullable: false),
                    last_day = table.Column<DateOnly>(type: "date", nullable: false),
                    home = table.Column<long>(type: "bigint", nullable: true),
                    facts = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_home_listings", x => x.number);
                });

            migrationBuilder.CreateTable(
                name: "home_markets",
                columns: table => new
                {
                    market = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    reads = table.Column<string>(type: "jsonb", nullable: false),
                    model = table.Column<string>(type: "jsonb", nullable: true),
                    waiting = table.Column<bool>(type: "boolean", nullable: false),
                    tried_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    matched_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_home_markets", x => x.market);
                });

            migrationBuilder.CreateTable(
                name: "home_pairs",
                columns: table => new
                {
                    a = table.Column<long>(type: "bigint", nullable: false),
                    b = table.Column<long>(type: "bigint", nullable: false),
                    market = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    joined_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    probability = table.Column<double>(type: "double precision", nullable: false),
                    bits = table.Column<double>(type: "double precision", nullable: false),
                    caution = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    reasons = table.Column<string>(type: "jsonb", nullable: false),
                    answer = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    answered_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    answered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    refused = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_home_pairs", x => new { x.a, x.b });
                });

            migrationBuilder.CreateIndex(
                name: "ix_home_listings_market_last_day",
                table: "home_listings",
                columns: new[] { "market", "last_day" });

            migrationBuilder.CreateIndex(
                name: "ix_home_listings_workflow_listing_id",
                table: "home_listings",
                columns: new[] { "workflow", "listing_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_home_pairs_market",
                table: "home_pairs",
                column: "market");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "home_listings");

            migrationBuilder.DropTable(
                name: "home_markets");

            migrationBuilder.DropTable(
                name: "home_pairs");
        }
    }
}
