using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckExecutionTestCounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FailedTests",
                table: "CheckExecutions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PassedTests",
                table: "CheckExecutions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SkippedTests",
                table: "CheckExecutions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TestsTrimmed",
                table: "CheckExecutions",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FailedTests",
                table: "CheckExecutions");

            migrationBuilder.DropColumn(
                name: "PassedTests",
                table: "CheckExecutions");

            migrationBuilder.DropColumn(
                name: "SkippedTests",
                table: "CheckExecutions");

            migrationBuilder.DropColumn(
                name: "TestsTrimmed",
                table: "CheckExecutions");
        }
    }
}
