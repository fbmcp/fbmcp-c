// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <summary>
    /// row_segments gets one partition per month instead of one per day (docs/database.md). PostgreSQL keeps memory and
    /// locks for every partition, so fifty years of history as 18,000 day tables exhausted both.
    /// </summary>
    [DbContext(typeof(FbmcpDbContext))]
    [Migration("20261225090000_MonthPartitions")]
    public partial class MonthPartitions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            // Outside a transaction, because it commits after every month.
            migrationBuilder.Sql(MonthPartitionsSql.Convert, suppressTransaction: true);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new System.NotSupportedException("Month partitions cannot go back to day partitions. Restore a backup instead.");
    }
}
