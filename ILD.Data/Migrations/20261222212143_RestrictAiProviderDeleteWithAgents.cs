using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class RestrictAiProviderDeleteWithAgents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AiAgents_AiProviders_AiProviderId",
                table: "AiAgents");

            migrationBuilder.AddForeignKey(
                name: "FK_AiAgents_AiProviders_AiProviderId",
                table: "AiAgents",
                column: "AiProviderId",
                principalTable: "AiProviders",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AiAgents_AiProviders_AiProviderId",
                table: "AiAgents");

            migrationBuilder.AddForeignKey(
                name: "FK_AiAgents_AiProviders_AiProviderId",
                table: "AiAgents",
                column: "AiProviderId",
                principalTable: "AiProviders",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
