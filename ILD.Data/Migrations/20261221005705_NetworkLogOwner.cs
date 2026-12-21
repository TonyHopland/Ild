using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class NetworkLogOwner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_NetworkLogEntries_Timestamp",
                table: "NetworkLogEntries");

            migrationBuilder.AddColumn<Guid>(
                name: "ChatSessionId",
                table: "NetworkLogEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RunId",
                table: "NetworkLogEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WorkItemId",
                table: "NetworkLogEntries",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_NetworkLogEntries_ChatSessionId",
                table: "NetworkLogEntries",
                column: "ChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_NetworkLogEntries_RunId",
                table: "NetworkLogEntries",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_NetworkLogEntries_Timestamp_Id",
                table: "NetworkLogEntries",
                columns: new[] { "Timestamp", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_NetworkLogEntries_WorkItemId",
                table: "NetworkLogEntries",
                column: "WorkItemId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_NetworkLogEntries_ChatSessionId",
                table: "NetworkLogEntries");

            migrationBuilder.DropIndex(
                name: "IX_NetworkLogEntries_RunId",
                table: "NetworkLogEntries");

            migrationBuilder.DropIndex(
                name: "IX_NetworkLogEntries_Timestamp_Id",
                table: "NetworkLogEntries");

            migrationBuilder.DropIndex(
                name: "IX_NetworkLogEntries_WorkItemId",
                table: "NetworkLogEntries");

            migrationBuilder.DropColumn(
                name: "ChatSessionId",
                table: "NetworkLogEntries");

            migrationBuilder.DropColumn(
                name: "RunId",
                table: "NetworkLogEntries");

            migrationBuilder.DropColumn(
                name: "WorkItemId",
                table: "NetworkLogEntries");

            migrationBuilder.CreateIndex(
                name: "IX_NetworkLogEntries_Timestamp",
                table: "NetworkLogEntries",
                column: "Timestamp");
        }
    }
}
