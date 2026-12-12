using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.WorkItemServer.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkItemLinkedIssueUrl : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LinkedIssueUrl",
                table: "WorkItems",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProposedLinkedIssueUrl",
                table: "WorkItemEditProposals",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SnapshotLinkedIssueUrl",
                table: "WorkItemEditProposals",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LinkedIssueUrl",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "ProposedLinkedIssueUrl",
                table: "WorkItemEditProposals");

            migrationBuilder.DropColumn(
                name: "SnapshotLinkedIssueUrl",
                table: "WorkItemEditProposals");
        }
    }
}
