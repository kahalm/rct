using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rct.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddRookHubLogin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RookHubConfirmedAt",
                table: "AppUsers",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RookHubUserId",
                table: "AppUsers",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AppUsers_RookHubUserId",
                table: "AppUsers",
                column: "RookHubUserId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AppUsers_RookHubUserId",
                table: "AppUsers");

            migrationBuilder.DropColumn(
                name: "RookHubConfirmedAt",
                table: "AppUsers");

            migrationBuilder.DropColumn(
                name: "RookHubUserId",
                table: "AppUsers");
        }
    }
}
