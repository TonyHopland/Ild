using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class DropOldActorSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChatControlledWorkItems");

            migrationBuilder.DropColumn(
                name: "Scope",
                table: "ExternalAgentGrants");

            migrationBuilder.DropColumn(
                name: "AllowCreateWorkItems",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "ControlLevel",
                table: "ChatSessions");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Scope",
                table: "ExternalAgentGrants",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "AllowCreateWorkItems",
                table: "ChatSessions",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "ControlLevel",
                table: "ChatSessions",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateTable(
                name: "ChatControlledWorkItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AddedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ChatSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatControlledWorkItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChatControlledWorkItems_ChatSessions_ChatSessionId",
                        column: x => x.ChatSessionId,
                        principalTable: "ChatSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChatControlledWorkItems_ChatSessionId_WorkItemId",
                table: "ChatControlledWorkItems",
                columns: new[] { "ChatSessionId", "WorkItemId" },
                unique: true);

            // The restored columns carry what the permissions allow, not their defaults: a default would widen every grant to Standard.
            migrationBuilder.Sql(ActorPermissionsToOldSettings.Sql);
        }
    }
}
