// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <summary>A dashboard can be shared read-only with every signed-in user; others see the owner's name.</summary>
    public partial class SharedDashboards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "owner_name",
                table: "dashboards",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "visibility",
                table: "dashboards",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "private");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "owner_name",
                table: "dashboards");

            migrationBuilder.DropColumn(
                name: "visibility",
                table: "dashboards");
        }
    }
}
