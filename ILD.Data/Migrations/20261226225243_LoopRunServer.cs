using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class LoopRunServer : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LoopRuns_WorkItemId_Active",
                table: "LoopRuns");

            migrationBuilder.AddColumn<bool>(
                name: "ItemToMove",
                table: "LoopRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "LoopRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ServerWait",
                table: "LoopRuns",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_LoopRuns_WorkItemId_Active",
                table: "LoopRuns",
                column: "WorkItemId",
                unique: true,
                filter: "\"Status\" IN (0, 4) AND \"ServerId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LoopRuns_WorkItemId_Server_Active",
                table: "LoopRuns",
                columns: new[] { "WorkItemId", "ServerId" },
                unique: true,
                filter: "\"Status\" IN (0, 4) AND \"ServerId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LoopRuns_WorkItemId_Active",
                table: "LoopRuns");

            migrationBuilder.DropIndex(
                name: "IX_LoopRuns_WorkItemId_Server_Active",
                table: "LoopRuns");

            migrationBuilder.DropColumn(
                name: "ItemToMove",
                table: "LoopRuns");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "LoopRuns");

            migrationBuilder.DropColumn(
                name: "ServerWait",
                table: "LoopRuns");

            migrationBuilder.CreateIndex(
                name: "IX_LoopRuns_WorkItemId_Active",
                table: "LoopRuns",
                column: "WorkItemId",
                unique: true,
                filter: "\"Status\" IN (0, 4)");
        }
    }
}
