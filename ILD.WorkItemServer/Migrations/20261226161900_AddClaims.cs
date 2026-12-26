using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.WorkItemServer.Migrations
{
    /// <inheritdoc />
    public partial class AddClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ClaimInstanceId",
                table: "WorkItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ClaimNumber",
                table: "WorkItems",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "ClaimedBranch",
                table: "WorkItems",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LapsedAt",
                table: "WorkItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LastInstanceId",
                table: "WorkItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StatusReason",
                table: "WorkItems",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "InstanceId",
                table: "WorkItemHistoryEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Instances",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    LastSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Instances", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SweepState",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    LastSweepAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SweepState", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "SweepState",
                columns: new[] { "Id", "LastSweepAt" },
                values: new object[] { 1, null });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Instances");

            migrationBuilder.DropTable(
                name: "SweepState");

            migrationBuilder.DropColumn(
                name: "ClaimInstanceId",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "ClaimNumber",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "ClaimedBranch",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "LapsedAt",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "LastInstanceId",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "StatusReason",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "InstanceId",
                table: "WorkItemHistoryEntries");
        }
    }
}
