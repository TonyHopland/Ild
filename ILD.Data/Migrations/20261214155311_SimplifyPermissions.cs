using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class SimplifyPermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ActorPermissionsSimplified.UpSql);

            migrationBuilder.DropColumn(
                name: "DefaultWorkItemPermissions_Edit",
                table: "Repositories");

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
                name: "Permissions_ActOnWorkItems",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_AnswerRuns",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "Permissions_ChangeGlobalVariables",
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

            migrationBuilder.RenameColumn(
                name: "Permissions_ControlRuns",
                table: "ExternalAgentGrants",
                newName: "Permissions_ManageRuns");

            migrationBuilder.RenameColumn(
                name: "Permissions_ChangeLoopTemplates",
                table: "ExternalAgentGrants",
                newName: "Permissions_EditWorkItems");

            migrationBuilder.RenameColumn(
                name: "Permissions_ControlRuns",
                table: "ChatSessions",
                newName: "Permissions_ManageRuns");

            migrationBuilder.RenameColumn(
                name: "Permissions_ChangeLoopTemplates",
                table: "ChatSessions",
                newName: "Permissions_EditWorkItems");

            migrationBuilder.RenameColumn(
                name: "Permissions_ControlRuns",
                table: "ChatSchedules",
                newName: "Permissions_ManageRuns");

            migrationBuilder.RenameColumn(
                name: "Permissions_ChangeLoopTemplates",
                table: "ChatSchedules",
                newName: "Permissions_EditWorkItems");

            migrationBuilder.AddColumn<string>(
                name: "DefaultWorkItemPermissions_CreateWorkItems",
                table: "Repositories",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "allow");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DefaultWorkItemPermissions_CreateWorkItems",
                table: "Repositories");

            migrationBuilder.RenameColumn(
                name: "Permissions_ManageRuns",
                table: "ExternalAgentGrants",
                newName: "Permissions_ControlRuns");

            migrationBuilder.RenameColumn(
                name: "Permissions_EditWorkItems",
                table: "ExternalAgentGrants",
                newName: "Permissions_ChangeLoopTemplates");

            migrationBuilder.RenameColumn(
                name: "Permissions_ManageRuns",
                table: "ChatSessions",
                newName: "Permissions_ControlRuns");

            migrationBuilder.RenameColumn(
                name: "Permissions_EditWorkItems",
                table: "ChatSessions",
                newName: "Permissions_ChangeLoopTemplates");

            migrationBuilder.RenameColumn(
                name: "Permissions_ManageRuns",
                table: "ChatSchedules",
                newName: "Permissions_ControlRuns");

            migrationBuilder.RenameColumn(
                name: "Permissions_EditWorkItems",
                table: "ChatSchedules",
                newName: "Permissions_ChangeLoopTemplates");

            migrationBuilder.AddColumn<string>(
                name: "DefaultWorkItemPermissions_Edit",
                table: "Repositories",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "ask");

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

            migrationBuilder.Sql(ActorPermissionsSimplified.DownSql);
        }
    }
}
