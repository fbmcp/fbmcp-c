using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AuthSplit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "user_name",
                table: "dashboard_shares",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            // The names the share dialog showed lived in portal_users. Keycloak owns them from now on, but a saved
            // share keeps the name it was given, so keep them before the table goes.
            migrationBuilder.Sql(
                "UPDATE dashboard_shares s SET user_name = u.name FROM portal_users u WHERE u.user_id = s.user_id AND s.user_name IS NULL;");

            migrationBuilder.DropTable(
                name: "portal_users");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "user_name",
                table: "dashboard_shares");

            migrationBuilder.CreateTable(
                name: "portal_users",
                columns: table => new
                {
                    user_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_portal_users", x => x.user_id);
                });

            migrationBuilder.Sql(
                "INSERT INTO portal_users (user_id, name, last_seen_at) SELECT DISTINCT s.user_id, COALESCE(s.user_name, s.user_id), now() FROM dashboard_shares s ON CONFLICT (user_id) DO NOTHING;");
        }
    }
}
