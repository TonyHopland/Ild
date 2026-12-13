using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.WorkItemServer.Migrations
{
    /// <inheritdoc />
    public partial class HandOverEditRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EditRequestHandover",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkItemId = table.Column<string>(type: "text", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    Snapshot = table.Column<string>(type: "text", nullable: true),
                    RequesterKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequesterId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunNodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    ChatReplySequence = table.Column<int>(type: "integer", nullable: true),
                    Reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecisionDeliveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EditRequestHandover", x => x.Id);
                });

            migrationBuilder.Sql(EditRequestsToHandover.Sql);

            migrationBuilder.DropTable(
                name: "WorkItemEditProposals");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EditRequestHandover");

            migrationBuilder.CreateTable(
                name: "WorkItemEditProposals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ChatReplySequence = table.Column<int>(type: "integer", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedByChatSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByExternalGrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByLoopRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByRunNodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecisionDeliveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ProposedAddDependenciesJson = table.Column<string>(type: "text", nullable: true),
                    ProposedBaseBranchOverride = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ProposedBranchNameOverride = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ProposedDescription = table.Column<string>(type: "text", nullable: true),
                    ProposedLinkedIssueUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    ProposedRemoveDependenciesJson = table.Column<string>(type: "text", nullable: true),
                    ProposedTagsJson = table.Column<string>(type: "text", nullable: true),
                    ProposedTitle = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ProposedUseExistingBranch = table.Column<bool>(type: "boolean", nullable: true),
                    Rationale = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    RejectionReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    SnapshotBaseBranchOverride = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    SnapshotBranchNameOverride = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    SnapshotDependenciesJson = table.Column<string>(type: "text", nullable: true),
                    SnapshotDescription = table.Column<string>(type: "text", nullable: true),
                    SnapshotLinkedIssueUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    SnapshotTagsJson = table.Column<string>(type: "text", nullable: false),
                    SnapshotTitle = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    SnapshotUseExistingBranch = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    WorkItemId = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkItemEditProposals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkItemEditProposals_WorkItems_WorkItemId",
                        column: x => x.WorkItemId,
                        principalTable: "WorkItems",
                        principalColumn: "InternalId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WorkItemEditProposals_CreatedByChatSessionId",
                table: "WorkItemEditProposals",
                column: "CreatedByChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkItemEditProposals_CreatedByExternalGrantId",
                table: "WorkItemEditProposals",
                column: "CreatedByExternalGrantId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkItemEditProposals_WorkItemId_Status",
                table: "WorkItemEditProposals",
                columns: new[] { "WorkItemId", "Status" });
        }
    }
}
