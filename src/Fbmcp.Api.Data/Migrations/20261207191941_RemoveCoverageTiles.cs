// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <summary>
    /// The <c>coverage</c> tile kind is gone (the portal retired its Coverage page). Saved coverage tiles are deleted,
    /// because a dashboard that still held one could no longer be read. Each changed dashboard's version goes up, so an
    /// open portal reloads it before it saves. The table does not change, only the tiles' JSON. Down restores nothing.
    /// </summary>
    [DbContext(typeof(FbmcpDbContext))]
    [Migration("20261207191941_RemoveCoverageTiles")]
    public partial class RemoveCoverageTiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(
                "UPDATE dashboards SET version = version + 1, tiles = COALESCE((SELECT jsonb_agg(t ORDER BY i) " +
                "FROM jsonb_array_elements(tiles) WITH ORDINALITY AS a(t, i) WHERE t->'spec'->>'kind' IS DISTINCT FROM 'coverage'), '[]'::jsonb) " +
                "WHERE tiles @> '[{\"spec\":{\"kind\":\"coverage\"}}]';");

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
