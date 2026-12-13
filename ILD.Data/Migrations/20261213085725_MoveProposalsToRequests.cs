using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class MoveProposalsToRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ChatReplySequence",
                table: "Requests",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RunNodeId",
                table: "Requests",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql(ProposalsToRequests.Sql);

            migrationBuilder.DropTable(
                name: "GlobalVariableProposals");

            migrationBuilder.DropTable(
                name: "HumanInputProposals");

            migrationBuilder.DropTable(
                name: "LoopTemplateProposals");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChatReplySequence",
                table: "Requests");

            migrationBuilder.DropColumn(
                name: "RunNodeId",
                table: "Requests");

            migrationBuilder.CreateTable(
                name: "GlobalVariableProposals",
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
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Rationale = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    RejectionReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    SnapshotUpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Value = table.Column<string>(type: "character varying(8192)", maxLength: 8192, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GlobalVariableProposals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HumanInputProposals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedByChatSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByExternalGrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByLoopRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecidedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    DecisionDeliveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Output = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Rationale = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    RejectionReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Text = table.Column<string>(type: "character varying(8192)", maxLength: 8192, nullable: false),
                    WorkItemId = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HumanInputProposals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LoopTemplateProposals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AppliedVersion = table.Column<int>(type: "integer", nullable: true),
                    BaseVersion = table.Column<int>(type: "integer", nullable: false),
                    ChatReplySequence = table.Column<int>(type: "integer", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedByChatSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByExternalGrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByLoopRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedByRunNodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecisionDeliveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Document = table.Column<string>(type: "text", nullable: false),
                    EditedBeforeSave = table.Column<bool>(type: "boolean", nullable: false),
                    Edits = table.Column<string>(type: "text", nullable: true),
                    LoopTemplateId = table.Column<Guid>(type: "uuid", nullable: false),
                    Rationale = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    RejectionReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LoopTemplateProposals", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GlobalVariableProposals_ChatSession_Pending",
                table: "GlobalVariableProposals",
                columns: new[] { "CreatedByChatSessionId", "NormalizedName" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_GlobalVariableProposals_CreatedByChatSessionId",
                table: "GlobalVariableProposals",
                column: "CreatedByChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_GlobalVariableProposals_CreatedByExternalGrantId",
                table: "GlobalVariableProposals",
                column: "CreatedByExternalGrantId");

            migrationBuilder.CreateIndex(
                name: "IX_GlobalVariableProposals_CreatedByLoopRunId",
                table: "GlobalVariableProposals",
                column: "CreatedByLoopRunId");

            migrationBuilder.CreateIndex(
                name: "IX_GlobalVariableProposals_Grant_Pending",
                table: "GlobalVariableProposals",
                columns: new[] { "CreatedByExternalGrantId", "NormalizedName" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_GlobalVariableProposals_LoopRun_Pending",
                table: "GlobalVariableProposals",
                columns: new[] { "CreatedByLoopRunId", "NormalizedName" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_GlobalVariableProposals_NormalizedName",
                table: "GlobalVariableProposals",
                column: "NormalizedName");

            migrationBuilder.CreateIndex(
                name: "IX_HumanInputProposals_ChatSession_Pending",
                table: "HumanInputProposals",
                columns: new[] { "CreatedByChatSessionId", "WorkItemId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_HumanInputProposals_CreatedByChatSessionId",
                table: "HumanInputProposals",
                column: "CreatedByChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_HumanInputProposals_CreatedByExternalGrantId",
                table: "HumanInputProposals",
                column: "CreatedByExternalGrantId");

            migrationBuilder.CreateIndex(
                name: "IX_HumanInputProposals_CreatedByLoopRunId",
                table: "HumanInputProposals",
                column: "CreatedByLoopRunId");

            migrationBuilder.CreateIndex(
                name: "IX_HumanInputProposals_Grant_Pending",
                table: "HumanInputProposals",
                columns: new[] { "CreatedByExternalGrantId", "WorkItemId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_HumanInputProposals_LoopRun_Pending",
                table: "HumanInputProposals",
                columns: new[] { "CreatedByLoopRunId", "WorkItemId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_HumanInputProposals_RunNodeId",
                table: "HumanInputProposals",
                column: "RunNodeId");

            migrationBuilder.CreateIndex(
                name: "IX_HumanInputProposals_WorkItemId",
                table: "HumanInputProposals",
                column: "WorkItemId");

            migrationBuilder.CreateIndex(
                name: "IX_LoopTemplateProposals_ChatSession_Pending",
                table: "LoopTemplateProposals",
                columns: new[] { "CreatedByChatSessionId", "LoopTemplateId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_LoopTemplateProposals_CreatedByChatSessionId",
                table: "LoopTemplateProposals",
                column: "CreatedByChatSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_LoopTemplateProposals_CreatedByExternalGrantId",
                table: "LoopTemplateProposals",
                column: "CreatedByExternalGrantId");

            migrationBuilder.CreateIndex(
                name: "IX_LoopTemplateProposals_CreatedByLoopRunId",
                table: "LoopTemplateProposals",
                column: "CreatedByLoopRunId");

            migrationBuilder.CreateIndex(
                name: "IX_LoopTemplateProposals_Grant_Pending",
                table: "LoopTemplateProposals",
                columns: new[] { "CreatedByExternalGrantId", "LoopTemplateId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_LoopTemplateProposals_LoopRun_Pending",
                table: "LoopTemplateProposals",
                columns: new[] { "CreatedByLoopRunId", "LoopTemplateId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_LoopTemplateProposals_LoopTemplateId",
                table: "LoopTemplateProposals",
                column: "LoopTemplateId");
        }
    }
}
