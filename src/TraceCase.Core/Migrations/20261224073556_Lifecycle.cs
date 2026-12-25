using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class Lifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "effective_on",
                table: "versions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "stage",
                table: "versions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "type_id",
                table: "documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "document_types",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    signature = table.Column<int>(type: "integer", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_document_types", x => x.id);
                });

            migrationBuilder.InsertData(
                table: "document_types",
                columns: new[] { "id", "active", "name", "signature" },
                values: new object[,]
                {
                    { new Guid("0193f000-0000-7000-8000-000000000001"), true, "制度", 2 },
                    { new Guid("0193f000-0000-7000-8000-000000000002"), true, "公告", 2 },
                    { new Guid("0193f000-0000-7000-8000-000000000003"), true, "內部表單", 1 }
                });

            migrationBuilder.CreateIndex(
                name: "ix_documents_type_id",
                table: "documents",
                column: "type_id");

            migrationBuilder.CreateIndex(
                name: "ix_document_types_name",
                table: "document_types",
                column: "name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_documents_document_types_type_id",
                table: "documents",
                column: "type_id",
                principalTable: "document_types",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_documents_document_types_type_id",
                table: "documents");

            migrationBuilder.DropTable(
                name: "document_types");

            migrationBuilder.DropIndex(
                name: "ix_documents_type_id",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "effective_on",
                table: "versions");

            migrationBuilder.DropColumn(
                name: "stage",
                table: "versions");

            migrationBuilder.DropColumn(
                name: "type_id",
                table: "documents");
        }
    }
}
