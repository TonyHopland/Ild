using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckTestResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReportError",
                table: "CheckExecutions",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CheckTestResults",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckExecutionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: false),
                    Message = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CheckTestResults", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CheckTestResults_CheckExecutions_CheckExecutionId",
                        column: x => x.CheckExecutionId,
                        principalTable: "CheckExecutions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CheckTestResults_CheckExecutionId",
                table: "CheckTestResults",
                column: "CheckExecutionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CheckTestResults");

            migrationBuilder.DropColumn(
                name: "ReportError",
                table: "CheckExecutions");
        }
    }
}
