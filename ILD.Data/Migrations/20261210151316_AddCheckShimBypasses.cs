using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckShimBypasses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CheckShimBypasses",
                table: "LoopRunNodes",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CheckShimBypasses",
                table: "LoopRunAnalyticsBuckets",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CheckShimBypasses",
                table: "LoopRunNodes");

            migrationBuilder.DropColumn(
                name: "CheckShimBypasses",
                table: "LoopRunAnalyticsBuckets");
        }
    }
}
