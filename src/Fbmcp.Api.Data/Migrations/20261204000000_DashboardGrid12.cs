// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <summary>
    /// Tile widths move from a 3-column grid to a 12-column grid, so tiles can also be a half or a quarter wide.
    /// Saved widths are multiplied by 4 (1/3 stays 1/3). The table does not change, only the tiles' JSON.
    /// </summary>
    [DbContext(typeof(FbmcpDbContext))]
    [Migration("20261204000000_DashboardGrid12")]
    public partial class DashboardGrid12 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(EachTile("jsonb_set(t, '{width}', to_jsonb(LEAST(12, (t->>'width')::int * 4)))"));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(EachTile("jsonb_set(t - 'height', '{width}', to_jsonb(GREATEST(1, LEAST(3, ROUND((t->>'width')::numeric / 4)::int))))"));

        /// <summary>Rewrites every tile <c>t</c> of every dashboard with <paramref name="tile"/>, in order.</summary>
        private static string EachTile(string tile) =>
            "UPDATE dashboards SET tiles = (SELECT jsonb_agg(" + tile + " ORDER BY i) " +
            "FROM jsonb_array_elements(tiles) WITH ORDINALITY AS a(t, i)) WHERE jsonb_array_length(tiles) > 0;";
    }
}
