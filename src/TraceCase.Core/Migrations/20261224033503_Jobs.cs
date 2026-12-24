using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class Jobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "cleared_by_id",
                table: "versions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "preview_notice",
                table: "versions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "waits",
                table: "jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cleared_by_id",
                table: "versions");

            migrationBuilder.DropColumn(
                name: "preview_notice",
                table: "versions");

            migrationBuilder.DropColumn(
                name: "waits",
                table: "jobs");
        }
    }
}
