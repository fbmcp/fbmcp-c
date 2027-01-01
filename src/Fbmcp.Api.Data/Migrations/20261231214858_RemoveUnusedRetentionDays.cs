using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemoveUnusedRetentionDays : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // An override that named only the removed periods says nothing any more.
            migrationBuilder.Sql("DELETE FROM workflow_retention_policies WHERE run_results_days = 0;");

            migrationBuilder.DropColumn(
                name: "hot_rows_days",
                table: "workflow_retention_policies");

            migrationBuilder.DropColumn(
                name: "warm_summaries_days",
                table: "workflow_retention_policies");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "hot_rows_days",
                table: "workflow_retention_policies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "warm_summaries_days",
                table: "workflow_retention_policies",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }
    }
}
