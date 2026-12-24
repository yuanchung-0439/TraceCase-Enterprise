using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class Destruction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "destruction_certificates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    approval_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<string>(type: "text", nullable: true),
                    space_name = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    backups_until = table.Column<DateOnly>(type: "date", nullable: false),
                    versions = table.Column<JsonDocument>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_destruction_certificates", x => x.id);
                    table.ForeignKey(
                        name: "fk_destruction_certificates_approvals_approval_id",
                        column: x => x.approval_id,
                        principalTable: "approvals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_destruction_certificates_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "routes",
                columns: new[] { "id", "kind", "level", "steps", "type_id" },
                values: new object[] { new Guid("0193f000-0000-7000-8000-000000000108"), 4, null, "[{\"name\":\"\\u6587\\u7BA1\",\"mode\":\"Any\",\"who\":\"Duty\",\"personId\":null,\"duty\":\"Records\",\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2}]", null });

            migrationBuilder.CreateIndex(
                name: "ix_destruction_certificates_approval_id",
                table: "destruction_certificates",
                column: "approval_id");

            migrationBuilder.CreateIndex(
                name: "ix_destruction_certificates_document_id",
                table: "destruction_certificates",
                column: "document_id",
                unique: true);

            migrationBuilder.Sql("""
                create function evidence_is_append_only() returns trigger language plpgsql as $$
                begin raise exception '% is append-only', tg_table_name; end $$;
                create trigger destruction_certificates_keep before update or delete on destruction_certificates
                    for each row execute function evidence_is_append_only();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("drop function evidence_is_append_only cascade");
            migrationBuilder.DropTable(
                name: "destruction_certificates");

            migrationBuilder.DeleteData(
                table: "routes",
                keyColumn: "id",
                keyValue: new Guid("0193f000-0000-7000-8000-000000000108"));
        }
    }
}
