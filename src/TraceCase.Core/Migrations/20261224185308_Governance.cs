using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class Governance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "archived_at",
                table: "documents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "destroyed_at",
                table: "documents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "next_review_on",
                table: "documents",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "retention_from",
                table: "document_types",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "retention_years",
                table: "document_types",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "review_months",
                table: "document_types",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "legal_holds",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    created_by_id = table.Column<Guid>(type: "uuid", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    released_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    released_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    release_note = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_legal_holds", x => x.id);
                    table.ForeignKey(
                        name: "fk_legal_holds_people_created_by_id",
                        column: x => x.created_by_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_legal_holds_people_released_by_id",
                        column: x => x.released_by_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "held_documents",
                columns: table => new
                {
                    hold_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_held_documents", x => new { x.hold_id, x.document_id });
                    table.ForeignKey(
                        name: "fk_held_documents_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_held_documents_legal_holds_hold_id",
                        column: x => x.hold_id,
                        principalTable: "legal_holds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.UpdateData(
                table: "document_types",
                keyColumn: "id",
                keyValue: new Guid("0193f000-0000-7000-8000-000000000001"),
                columns: new[] { "retention_from", "retention_years", "review_months" },
                values: new object[] { 0, null, null });

            migrationBuilder.UpdateData(
                table: "document_types",
                keyColumn: "id",
                keyValue: new Guid("0193f000-0000-7000-8000-000000000002"),
                columns: new[] { "retention_from", "retention_years", "review_months" },
                values: new object[] { 0, null, null });

            migrationBuilder.UpdateData(
                table: "document_types",
                keyColumn: "id",
                keyValue: new Guid("0193f000-0000-7000-8000-000000000003"),
                columns: new[] { "retention_from", "retention_years", "review_months" },
                values: new object[] { 0, null, null });

            migrationBuilder.CreateIndex(
                name: "ix_held_documents_document_id",
                table: "held_documents",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "ix_legal_holds_created_by_id",
                table: "legal_holds",
                column: "created_by_id");

            migrationBuilder.CreateIndex(
                name: "ix_legal_holds_released_by_id",
                table: "legal_holds",
                column: "released_by_id");
            // The last line of defence: whatever the program forgets, a held document stays.
            migrationBuilder.Sql("""
                create function keep_held() returns trigger language plpgsql as $$
                declare target uuid := (to_jsonb(old) ->> case tg_table_name when 'documents' then 'id' else 'document_id' end)::uuid;
                begin
                    if tg_table_name = 'renditions' then select document_id into target from versions where id = (to_jsonb(old) ->> 'version_id')::uuid; end if;
                    if exists (select from held_documents h join legal_holds l on l.id = h.hold_id where h.document_id = target and l.released_at is null) then
                        raise exception 'document % is under a legal hold', target;
                    end if;
                    return case tg_op when 'DELETE' then old else new end;
                end $$;
                create trigger documents_keep_held before delete on documents for each row execute function keep_held();
                create trigger documents_keep_held_marks before update of deleted_at, destroyed_at on documents for each row
                    when (old.deleted_at is null and new.deleted_at is not null or old.destroyed_at is null and new.destroyed_at is not null) execute function keep_held();
                create trigger versions_keep_held before delete on versions for each row execute function keep_held();
                create trigger versions_keep_held_files before update of object_key, sha256 on versions for each row
                    when (old.object_key is not null and new.object_key is null or old.sha256 is not null and new.sha256 is distinct from old.sha256) execute function keep_held();
                create trigger renditions_keep_held before delete on renditions for each row execute function keep_held();
                create trigger held_documents_keep_held before update or delete on held_documents for each row execute function keep_held();
                create function keep_hold() returns trigger language plpgsql as $$
                begin raise exception 'a legal hold is never removed, only released'; end $$;
                create trigger legal_holds_keep before delete on legal_holds for each row execute function keep_hold();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("drop function keep_held cascade; drop function keep_hold cascade");
            migrationBuilder.DropTable(
                name: "held_documents");

            migrationBuilder.DropTable(
                name: "legal_holds");

            migrationBuilder.DropColumn(
                name: "archived_at",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "destroyed_at",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "next_review_on",
                table: "documents");

            migrationBuilder.DropColumn(
                name: "retention_from",
                table: "document_types");

            migrationBuilder.DropColumn(
                name: "retention_years",
                table: "document_types");

            migrationBuilder.DropColumn(
                name: "review_months",
                table: "document_types");
        }
    }
}
