using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class IssueProvider : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "IssueProject",
                table: "Repositories",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "IssueProviderId",
                table: "Repositories",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Repositories_IssueProviderId",
                table: "Repositories",
                column: "IssueProviderId");

            migrationBuilder.AddForeignKey(
                name: "FK_Repositories_RemoteProviders_IssueProviderId",
                table: "Repositories",
                column: "IssueProviderId",
                principalTable: "RemoteProviders",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Repositories_RemoteProviders_IssueProviderId",
                table: "Repositories");

            migrationBuilder.DropIndex(
                name: "IX_Repositories_IssueProviderId",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "IssueProject",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "IssueProviderId",
                table: "Repositories");
        }
    }
}
