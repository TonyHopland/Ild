using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAiSettingsJson : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Settings",
                table: "AiProviders",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Unconverted",
                table: "AiProviders",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Settings",
                table: "AiAgents",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Unconverted",
                table: "AiAgents",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Settings",
                table: "AiProviders");

            migrationBuilder.DropColumn(
                name: "Unconverted",
                table: "AiProviders");

            migrationBuilder.DropColumn(
                name: "Settings",
                table: "AiAgents");

            migrationBuilder.DropColumn(
                name: "Unconverted",
                table: "AiAgents");
        }
    }
}
