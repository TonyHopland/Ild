using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Requests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WorkItemId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    TargetKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    Snapshot = table.Column<string>(type: "text", nullable: true),
                    RequesterKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequesterId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequesterDetail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    DecidedByKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    DecidedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    FailureMessage = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecisionDeliveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Requests", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Requests_Requester_Target_Pending",
                table: "Requests",
                columns: new[] { "RequesterKind", "RequesterId", "TargetKey" },
                unique: true,
                filter: "\"State\" = 'pending'");

            migrationBuilder.CreateIndex(
                name: "IX_Requests_RequesterKind_RequesterId",
                table: "Requests",
                columns: new[] { "RequesterKind", "RequesterId" });

            migrationBuilder.CreateIndex(
                name: "IX_Requests_State",
                table: "Requests",
                column: "State");

            migrationBuilder.CreateIndex(
                name: "IX_Requests_WorkItemId",
                table: "Requests",
                column: "WorkItemId");

            migrationBuilder.Sql(@"
                INSERT INTO ""Requests"" (""Id"", ""Kind"", ""WorkItemId"", ""TargetKey"", ""Payload"", ""Snapshot"", ""RequesterKind"", ""RequesterId"",
                    ""RequesterDetail"", ""State"", ""DecidedByKind"", ""DecidedBy"", ""DecidedAt"", ""Reason"", ""Outcome"", ""FailureMessage"", ""CreatedAt"", ""DecisionDeliveredAt"")
                SELECT p.""Id"", 'issueComment', p.""WorkItemId"", 'issueComment:' || p.""WorkItemId"",
                    jsonb_build_object('issueUrl', p.""IssueUrl"", 'body', p.""Body"")::text, NULL,
                    CASE WHEN p.""CreatedByLoopRunId"" IS NOT NULL THEN 'run' WHEN p.""CreatedByChatSessionId"" IS NOT NULL THEN 'chat' ELSE 'grant' END,
                    COALESCE(p.""CreatedByLoopRunId"", p.""CreatedByChatSessionId"", p.""CreatedByExternalGrantId""),
                    NULL,
                    CASE p.""Status"" WHEN 0 THEN 'pending' WHEN 1 THEN 'approved' WHEN 2 THEN 'rejected' ELSE 'stale' END,
                    CASE WHEN p.""Status"" IN (1, 2) AND p.""DecidedBy"" IS NOT NULL THEN 'human' END,
                    CASE WHEN p.""Status"" IN (1, 2) THEN p.""DecidedBy"" END,
                    p.""DecidedAt"",
                    CASE WHEN p.""Status"" = 4 THEN 'Superseded by a newer request.' ELSE p.""RejectionReason"" END,
                    p.""PostedCommentUrl"", p.""FailureMessage"", p.""CreatedAt"", p.""DecisionDeliveredAt""
                FROM ""IssueCommentProposals"" p
                WHERE COALESCE(p.""CreatedByLoopRunId"", p.""CreatedByChatSessionId"", p.""CreatedByExternalGrantId"") IS NOT NULL;
            ");

            migrationBuilder.DropTable(
                name: "IssueCommentProposals");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Requests");

            migrationBuilder.CreateTable(
                name: "IssueCommentProposals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Body = table.Column<string>(type: "character varying(8192)", maxLength: 8192, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedByChatSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByExternalGrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByLoopRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecidedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    DecisionDeliveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FailureMessage = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    IssueUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    PostedCommentUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    RejectionReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    WorkItemId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IssueCommentProposals", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IssueCommentProposals_ChatSession_Pending",
                table: "IssueCommentProposals",
                columns: new[] { "CreatedByChatSessionId", "WorkItemId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_IssueCommentProposals_CreatedByChatSessionId",
                table: "IssueCommentProposals",
                column: "CreatedByChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_IssueCommentProposals_CreatedByExternalGrantId",
                table: "IssueCommentProposals",
                column: "CreatedByExternalGrantId");

            migrationBuilder.CreateIndex(
                name: "IX_IssueCommentProposals_CreatedByLoopRunId",
                table: "IssueCommentProposals",
                column: "CreatedByLoopRunId");

            migrationBuilder.CreateIndex(
                name: "IX_IssueCommentProposals_Grant_Pending",
                table: "IssueCommentProposals",
                columns: new[] { "CreatedByExternalGrantId", "WorkItemId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_IssueCommentProposals_LoopRun_Pending",
                table: "IssueCommentProposals",
                columns: new[] { "CreatedByLoopRunId", "WorkItemId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_IssueCommentProposals_WorkItemId",
                table: "IssueCommentProposals",
                column: "WorkItemId");
        }
    }
}
