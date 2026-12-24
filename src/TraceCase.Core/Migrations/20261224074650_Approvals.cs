using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class Approvals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "confirmed_at",
                table: "sessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "approvals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    kind = table.Column<int>(type: "integer", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    requester_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    amount = table.Column<decimal>(type: "numeric", nullable: true),
                    terms = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                    state = table.Column<int>(type: "integer", nullable: false),
                    current_step = table.Column<int>(type: "integer", nullable: false),
                    due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_approvals", x => x.id);
                    table.ForeignKey(
                        name: "fk_approvals_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_approvals_people_requester_id",
                        column: x => x.requester_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_approvals_versions_version_id",
                        column: x => x.version_id,
                        principalTable: "versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "delegations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    delegate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    from = table.Column<DateOnly>(type: "date", nullable: false),
                    to = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_delegations", x => x.id);
                    table.ForeignKey(
                        name: "fk_delegations_people_delegate_id",
                        column: x => x.delegate_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_delegations_people_person_id",
                        column: x => x.person_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "routes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<int>(type: "integer", nullable: false),
                    type_id = table.Column<Guid>(type: "uuid", nullable: true),
                    level = table.Column<int>(type: "integer", nullable: true),
                    steps = table.Column<string>(type: "jsonb", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_routes", x => x.id);
                    table.ForeignKey(
                        name: "fk_routes_document_types_type_id",
                        column: x => x.type_id,
                        principalTable: "document_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "approval_steps",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    approval_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    mode = table.Column<int>(type: "integer", nullable: false),
                    due_days = table.Column<int>(type: "integer", nullable: false),
                    duty = table.Column<int>(type: "integer", nullable: true),
                    round = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_approval_steps", x => x.id);
                    table.ForeignKey(
                        name: "fk_approval_steps_approvals_approval_id",
                        column: x => x.approval_id,
                        principalTable: "approvals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "seats",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    step_id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    added_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    replaced_by_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_seats", x => x.id);
                    table.ForeignKey(
                        name: "fk_seats_approval_steps_step_id",
                        column: x => x.step_id,
                        principalTable: "approval_steps",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_seats_people_person_id",
                        column: x => x.person_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "decisions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    seat_id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    on_behalf_of_id = table.Column<Guid>(type: "uuid", nullable: true),
                    verdict = table.Column<int>(type: "integer", nullable: false),
                    round = table.Column<int>(type: "integer", nullable: false),
                    comment = table.Column<string>(type: "text", nullable: true),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_decisions", x => x.id);
                    table.ForeignKey(
                        name: "fk_decisions_people_person_id",
                        column: x => x.person_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_decisions_seats_seat_id",
                        column: x => x.seat_id,
                        principalTable: "seats",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "routes",
                columns: new[] { "id", "kind", "level", "steps", "type_id" },
                values: new object[,]
                {
                    { new Guid("0193f000-0000-7000-8000-000000000101"), 0, null, "[{\"name\":\"\\u76F4\\u5C6C\\u4E3B\\u7BA1\",\"mode\":\"Any\",\"who\":\"RequesterManager\",\"personId\":null,\"duty\":null,\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2},{\"name\":\"\\u7A3D\\u6838\",\"mode\":\"Any\",\"who\":\"Duty\",\"personId\":null,\"duty\":\"Audit\",\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2}]", new Guid("0193f000-0000-7000-8000-000000000001") },
                    { new Guid("0193f000-0000-7000-8000-000000000102"), 0, null, "[{\"name\":\"\\u76F4\\u5C6C\\u4E3B\\u7BA1\",\"mode\":\"Any\",\"who\":\"RequesterManager\",\"personId\":null,\"duty\":null,\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2}]", new Guid("0193f000-0000-7000-8000-000000000002") },
                    { new Guid("0193f000-0000-7000-8000-000000000103"), 0, null, "[{\"name\":\"\\u76F4\\u5C6C\\u4E3B\\u7BA1\",\"mode\":\"Any\",\"who\":\"RequesterManager\",\"personId\":null,\"duty\":null,\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2}]", new Guid("0193f000-0000-7000-8000-000000000003") },
                    { new Guid("0193f000-0000-7000-8000-000000000104"), 1, null, "[{\"name\":\"\\u76F4\\u5C6C\\u4E3B\\u7BA1\",\"mode\":\"Any\",\"who\":\"RequesterManager\",\"personId\":null,\"duty\":null,\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2}]", null },
                    { new Guid("0193f000-0000-7000-8000-000000000105"), 2, null, "[{\"name\":\"\\u76F4\\u5C6C\\u4E3B\\u7BA1\",\"mode\":\"Any\",\"who\":\"RequesterManager\",\"personId\":null,\"duty\":null,\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2},{\"name\":\"\\u8CC7\\u5B89\",\"mode\":\"Any\",\"who\":\"Duty\",\"personId\":null,\"duty\":\"Security\",\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2}]", null },
                    { new Guid("0193f000-0000-7000-8000-000000000106"), 3, 2, "[{\"name\":\"\\u90E8\\u9580\\u4E3B\\u7BA1\",\"mode\":\"Any\",\"who\":\"DepartmentManager\",\"personId\":null,\"duty\":null,\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2}]", null },
                    { new Guid("0193f000-0000-7000-8000-000000000107"), 3, 3, "[{\"name\":\"\\u90E8\\u9580\\u4E3B\\u7BA1\",\"mode\":\"Any\",\"who\":\"DepartmentManager\",\"personId\":null,\"duty\":null,\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2},{\"name\":\"\\u8CC7\\u5B89\",\"mode\":\"Any\",\"who\":\"Duty\",\"personId\":null,\"duty\":\"Security\",\"fromLevel\":null,\"fromAmount\":null,\"dueDays\":2}]", null }
                });

            migrationBuilder.CreateIndex(
                name: "ix_approval_steps_approval_id_order",
                table: "approval_steps",
                columns: new[] { "approval_id", "order" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_approvals_document_id",
                table: "approvals",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "ix_approvals_requester_id_id",
                table: "approvals",
                columns: new[] { "requester_id", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_approvals_state",
                table: "approvals",
                column: "state");

            migrationBuilder.CreateIndex(
                name: "ix_approvals_version_id",
                table: "approvals",
                column: "version_id");

            migrationBuilder.CreateIndex(
                name: "ix_decisions_person_id",
                table: "decisions",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_decisions_seat_id",
                table: "decisions",
                column: "seat_id");

            migrationBuilder.CreateIndex(
                name: "ix_delegations_delegate_id",
                table: "delegations",
                column: "delegate_id");

            migrationBuilder.CreateIndex(
                name: "ix_delegations_person_id",
                table: "delegations",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_routes_kind_type_id_level",
                table: "routes",
                columns: new[] { "kind", "type_id", "level" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_routes_type_id",
                table: "routes",
                column: "type_id");

            migrationBuilder.CreateIndex(
                name: "ix_seats_person_id",
                table: "seats",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_seats_step_id",
                table: "seats",
                column: "step_id");

            migrationBuilder.Sql("""
                create function rows_are_append_only() returns trigger language plpgsql as $$
                begin raise exception '% is append-only', tg_table_name; end $$;
                create trigger decisions_keep_rows before update or delete on decisions
                    for each row execute function rows_are_append_only();
                create trigger decisions_keep_table before truncate on decisions
                    for each statement execute function rows_are_append_only();
                do $$ begin
                    if exists (select from pg_roles where rolname = 'tracecase_app') then
                        revoke update, delete, truncate on decisions from tracecase_app;
                    end if;
                end $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("drop function rows_are_append_only cascade");

            migrationBuilder.DropTable(
                name: "decisions");

            migrationBuilder.DropTable(
                name: "delegations");

            migrationBuilder.DropTable(
                name: "routes");

            migrationBuilder.DropTable(
                name: "seats");

            migrationBuilder.DropTable(
                name: "approval_steps");

            migrationBuilder.DropTable(
                name: "approvals");

            migrationBuilder.DropColumn(
                name: "confirmed_at",
                table: "sessions");
        }
    }
}
