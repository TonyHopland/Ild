using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddActorPermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Permissions_ActOnWorkItems",
                table: "ExternalAgentGrants",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_AnswerRuns",
                table: "ExternalAgentGrants",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ChangeGlobalVariables",
                table: "ExternalAgentGrants",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ChangeLoopTemplates",
                table: "ExternalAgentGrants",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ControlRuns",
                table: "ExternalAgentGrants",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_CreateWorkItems",
                table: "ExternalAgentGrants",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_Scope",
                table: "ExternalAgentGrants",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "own");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ActOnWorkItems",
                table: "ChatSessions",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_AnswerRuns",
                table: "ChatSessions",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ChangeGlobalVariables",
                table: "ChatSessions",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ChangeLoopTemplates",
                table: "ChatSessions",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ControlRuns",
                table: "ChatSessions",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_CreateWorkItems",
                table: "ChatSessions",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_Scope",
                table: "ChatSessions",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "own");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ActOnWorkItems",
                table: "ChatSchedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_AnswerRuns",
                table: "ChatSchedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ChangeGlobalVariables",
                table: "ChatSchedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ChangeLoopTemplates",
                table: "ChatSchedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_ControlRuns",
                table: "ChatSchedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_CreateWorkItems",
                table: "ChatSchedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "off");

            migrationBuilder.AddColumn<string>(
                name: "Permissions_Scope",
                table: "ChatSchedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "own");

            migrationBuilder.CreateTable(
                name: "ActorSelectedWorkItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ChatSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExternalAgentGrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkItemId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AddedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ActorSelectedWorkItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ActorSelectedWorkItems_ChatSessions_ChatSessionId",
                        column: x => x.ChatSessionId,
                        principalTable: "ChatSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ActorSelectedWorkItems_ExternalAgentGrants_ExternalAgentGra~",
                        column: x => x.ExternalAgentGrantId,
                        principalTable: "ExternalAgentGrants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ActorSelectedWorkItems_ChatSessionId_WorkItemId",
                table: "ActorSelectedWorkItems",
                columns: new[] { "ChatSessionId", "WorkItemId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ActorSelectedWorkItems_ExternalAgentGrantId_WorkItemId",
                table: "ActorSelectedWorkItems",
                columns: new[] { "ExternalAgentGrantId", "WorkItemId" },
                unique: true);

            migrationBuilder.Sql(ActorPermissionsFromOldSettings.Sql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ActorSelectedWorkItems");

            migrationBuilder.DropColumn(
                name: "Permissions_ActOnWorkItems",
                table: "ExternalAgentGrants");

            migrationBuilder.DropColumn(
                name: "Permissions_AnswerRuns",
                table: "ExternalAgentGrants");

            migrationBuilder.DropColumn(
                name: "Permissions_ChangeGlobalVariables",
                table: "ExternalAgentGrants");

            migrationBuilder.DropColumn(
                name: "Permissions_ChangeLoopTemplates",
                table: "ExternalAgentGrants");

            migrationBuilder.DropColumn(
                name: "Permissions_ControlRuns",
                table: "ExternalAgentGrants");

            migrationBuilder.DropColumn(
                name: "Permissions_CreateWorkItems",
                table: "ExternalAgentGrants");

            migrationBuilder.DropColumn(
                name: "Permissions_Scope",
                table: "ExternalAgentGrants");

            migrationBuilder.DropColumn(
                name: "Permissions_ActOnWorkItems",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_AnswerRuns",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_ChangeGlobalVariables",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_ChangeLoopTemplates",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_ControlRuns",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_CreateWorkItems",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_Scope",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_ActOnWorkItems",
                table: "ChatSchedules");

            migrationBuilder.DropColumn(
                name: "Permissions_AnswerRuns",
                table: "ChatSchedules");

            migrationBuilder.DropColumn(
                name: "Permissions_ChangeGlobalVariables",
                table: "ChatSchedules");

            migrationBuilder.DropColumn(
                name: "Permissions_ChangeLoopTemplates",
                table: "ChatSchedules");

            migrationBuilder.DropColumn(
                name: "Permissions_ControlRuns",
                table: "ChatSchedules");

            migrationBuilder.DropColumn(
                name: "Permissions_CreateWorkItems",
                table: "ChatSchedules");

            migrationBuilder.DropColumn(
                name: "Permissions_Scope",
                table: "ChatSchedules");
        }
    }
}
