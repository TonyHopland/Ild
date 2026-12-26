using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ILD.WorkItemServer.Migrations
{
    /// <inheritdoc />
    public partial class ServerIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NoNewClaimsBefore",
                table: "SweepState",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServerId",
                table: "SweepState",
                type: "uuid",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "SweepState",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "NoNewClaimsBefore", "ServerId" },
                values: new object[] { null, null });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NoNewClaimsBefore",
                table: "SweepState");

            migrationBuilder.DropColumn(
                name: "ServerId",
                table: "SweepState");
        }
    }
}
