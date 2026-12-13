using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRepositoryDefaultWorkItemPermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DefaultWorkItemPermissions_Edit",
                table: "Repositories",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "ask");

            migrationBuilder.AddColumn<string>(
                name: "DefaultWorkItemPermissions_IssueComments",
                table: "Repositories",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "ask");

            migrationBuilder.AddColumn<string>(
                name: "DefaultWorkItemPermissions_Merge",
                table: "Repositories",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "ask");

            migrationBuilder.AddColumn<string>(
                name: "DefaultWorkItemPermissions_OpenPr",
                table: "Repositories",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "allow");

            migrationBuilder.AddColumn<string>(
                name: "DefaultWorkItemPermissions_PrComments",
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
                name: "DefaultWorkItemPermissions_Edit",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "DefaultWorkItemPermissions_IssueComments",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "DefaultWorkItemPermissions_Merge",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "DefaultWorkItemPermissions_OpenPr",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "DefaultWorkItemPermissions_PrComments",
                table: "Repositories");
        }
    }
}
