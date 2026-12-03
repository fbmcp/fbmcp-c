// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Segments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // report_rows (one heap row and five index entries per log row) becomes the segment store (docs/performance/segment-storage.md).
            migrationBuilder.Sql("DROP TABLE report_rows");
            migrationBuilder.Sql(SegmentsSql.Create);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(SegmentsSql.Drop);
            migrationBuilder.Sql(InitialSql.ReportRows);
            migrationBuilder.CreateIndex(
                name: "ix_report_rows_run_id",
                table: "report_rows",
                column: "run_id");
        }
    }
}
