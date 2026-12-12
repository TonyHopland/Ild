using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddIssueCommentProposals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IssueCommentProposals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    IssueUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    Body = table.Column<string>(type: "character varying(8192)", maxLength: 8192, nullable: false),
                    CreatedByLoopRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByChatSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByExternalGrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    RejectionReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    DecidedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PostedCommentUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    FailureMessage = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecisionDeliveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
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

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IssueCommentProposals");
        }
    }
}
