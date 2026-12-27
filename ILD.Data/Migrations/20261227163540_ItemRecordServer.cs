using System;
using System.Linq;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class ItemRecordServer : Migration
    {
        /// <summary>What is stored counts as belonging to the server in use; with none known yet it stays unnamed.</summary>
        public static readonly string StampSql = string.Concat(new[]
        {
            ("ActorSelectedWorkItems", ""),
            ("ChatFollowedWorkItems", ""),
            ("ChatWakeUps", " WHERE \"WorkItemId\" <> ''"),
            ("Requests", " WHERE \"WorkItemId\" IS NOT NULL OR \"Kind\" = 'createWorkItem'"),
            ("AgentAttachments", ""),
            ("WorkItemStatusReasons", ""),
            ("NetworkLogEntries", " WHERE \"WorkItemId\" IS NOT NULL"),
        }.Select(t => $"UPDATE \"{t.Item1}\" SET \"ServerId\" = (SELECT \"Value\"::uuid FROM \"AppSettings\" WHERE \"Key\" = 'workItemServer.serverId'){t.Item2};\n"));

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_WorkItemStatusReasons",
                table: "WorkItemStatusReasons");

            migrationBuilder.DropIndex(
                name: "IX_Requests_Requester_Target_Pending",
                table: "Requests");

            migrationBuilder.DropIndex(
                name: "IX_ChatFollowedWorkItems_ChatSessionId_WorkItemId",
                table: "ChatFollowedWorkItems");

            migrationBuilder.DropIndex(
                name: "IX_ActorSelectedWorkItems_ChatSessionId_WorkItemId",
                table: "ActorSelectedWorkItems");

            migrationBuilder.DropIndex(
                name: "IX_ActorSelectedWorkItems_ExternalAgentGrantId_WorkItemId",
                table: "ActorSelectedWorkItems");

            migrationBuilder.AddColumn<Guid>(
                name: "Id",
                table: "WorkItemStatusReasons",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "WorkItemStatusReasons",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "Requests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "NetworkLogEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "ChatWakeUps",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "ChatFollowedWorkItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "AgentAttachments",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "ActorSelectedWorkItems",
                type: "uuid",
                nullable: true);

            // Every row got the same default id; each needs its own before it can be the key.
            migrationBuilder.Sql("UPDATE \"WorkItemStatusReasons\" SET \"Id\" = gen_random_uuid();");

            migrationBuilder.AddPrimaryKey(
                name: "PK_WorkItemStatusReasons",
                table: "WorkItemStatusReasons",
                column: "Id");

            migrationBuilder.Sql(StampSql);

            migrationBuilder.CreateIndex(
                name: "IX_WorkItemStatusReasons_WorkItem",
                table: "WorkItemStatusReasons",
                column: "WorkItemId",
                unique: true,
                filter: "\"ServerId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkItemStatusReasons_WorkItem_Server",
                table: "WorkItemStatusReasons",
                columns: new[] { "WorkItemId", "ServerId" },
                unique: true,
                filter: "\"ServerId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Requests_Requester_Target_Pending",
                table: "Requests",
                columns: new[] { "RequesterKind", "RequesterId", "TargetKey" },
                unique: true,
                filter: "\"State\" = 'pending' AND \"ServerId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Requests_Requester_Target_Pending_Server",
                table: "Requests",
                columns: new[] { "RequesterKind", "RequesterId", "TargetKey", "ServerId" },
                unique: true,
                filter: "\"State\" = 'pending' AND \"ServerId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ChatFollowedWorkItems_Chat",
                table: "ChatFollowedWorkItems",
                columns: new[] { "ChatSessionId", "WorkItemId" },
                unique: true,
                filter: "\"ServerId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ChatFollowedWorkItems_Chat_Server",
                table: "ChatFollowedWorkItems",
                columns: new[] { "ChatSessionId", "WorkItemId", "ServerId" },
                unique: true,
                filter: "\"ServerId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ActorSelectedWorkItems_Chat",
                table: "ActorSelectedWorkItems",
                columns: new[] { "ChatSessionId", "WorkItemId" },
                unique: true,
                filter: "\"ServerId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ActorSelectedWorkItems_Chat_Server",
                table: "ActorSelectedWorkItems",
                columns: new[] { "ChatSessionId", "WorkItemId", "ServerId" },
                unique: true,
                filter: "\"ServerId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ActorSelectedWorkItems_Grant",
                table: "ActorSelectedWorkItems",
                columns: new[] { "ExternalAgentGrantId", "WorkItemId" },
                unique: true,
                filter: "\"ServerId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ActorSelectedWorkItems_Grant_Server",
                table: "ActorSelectedWorkItems",
                columns: new[] { "ExternalAgentGrantId", "WorkItemId", "ServerId" },
                unique: true,
                filter: "\"ServerId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_WorkItemStatusReasons",
                table: "WorkItemStatusReasons");

            migrationBuilder.DropIndex(
                name: "IX_WorkItemStatusReasons_WorkItem",
                table: "WorkItemStatusReasons");

            migrationBuilder.DropIndex(
                name: "IX_WorkItemStatusReasons_WorkItem_Server",
                table: "WorkItemStatusReasons");

            migrationBuilder.DropIndex(
                name: "IX_Requests_Requester_Target_Pending",
                table: "Requests");

            migrationBuilder.DropIndex(
                name: "IX_Requests_Requester_Target_Pending_Server",
                table: "Requests");

            migrationBuilder.DropIndex(
                name: "IX_ChatFollowedWorkItems_Chat",
                table: "ChatFollowedWorkItems");

            migrationBuilder.DropIndex(
                name: "IX_ChatFollowedWorkItems_Chat_Server",
                table: "ChatFollowedWorkItems");

            migrationBuilder.DropIndex(
                name: "IX_ActorSelectedWorkItems_Chat",
                table: "ActorSelectedWorkItems");

            migrationBuilder.DropIndex(
                name: "IX_ActorSelectedWorkItems_Chat_Server",
                table: "ActorSelectedWorkItems");

            migrationBuilder.DropIndex(
                name: "IX_ActorSelectedWorkItems_Grant",
                table: "ActorSelectedWorkItems");

            migrationBuilder.DropIndex(
                name: "IX_ActorSelectedWorkItems_Grant_Server",
                table: "ActorSelectedWorkItems");

            migrationBuilder.DropColumn(
                name: "Id",
                table: "WorkItemStatusReasons");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "WorkItemStatusReasons");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "Requests");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "NetworkLogEntries");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "ChatWakeUps");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "ChatFollowedWorkItems");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "AgentAttachments");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "ActorSelectedWorkItems");

            migrationBuilder.AddPrimaryKey(
                name: "PK_WorkItemStatusReasons",
                table: "WorkItemStatusReasons",
                column: "WorkItemId");

            migrationBuilder.CreateIndex(
                name: "IX_Requests_Requester_Target_Pending",
                table: "Requests",
                columns: new[] { "RequesterKind", "RequesterId", "TargetKey" },
                unique: true,
                filter: "\"State\" = 'pending'");

            migrationBuilder.CreateIndex(
                name: "IX_ChatFollowedWorkItems_ChatSessionId_WorkItemId",
                table: "ChatFollowedWorkItems",
                columns: new[] { "ChatSessionId", "WorkItemId" },
                unique: true);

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
        }
    }
}
