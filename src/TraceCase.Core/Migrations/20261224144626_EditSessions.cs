using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class EditSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "edit_sessions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    base_version_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state = table.Column<int>(type: "integer", nullable: false),
                    working_key = table.Column<string>(type: "text", nullable: true),
                    working_sha256 = table.Column<string>(type: "text", nullable: true),
                    working_size = table.Column<long>(type: "bigint", nullable: false),
                    saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    version_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_edit_sessions", x => x.id);
                    table.ForeignKey(
                        name: "fk_edit_sessions_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_edit_sessions_versions_base_version_id",
                        column: x => x.base_version_id,
                        principalTable: "versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_edit_sessions_versions_version_id",
                        column: x => x.version_id,
                        principalTable: "versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "edit_seats",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sign_in_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    joined_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    left = table.Column<bool>(type: "boolean", nullable: false),
                    changed = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_edit_seats", x => x.id);
                    table.ForeignKey(
                        name: "fk_edit_seats_edit_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "edit_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_edit_seats_people_person_id",
                        column: x => x.person_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_edit_seats_person_id",
                table: "edit_seats",
                column: "person_id");

            migrationBuilder.CreateIndex(
                name: "ix_edit_seats_session_id",
                table: "edit_seats",
                column: "session_id");

            migrationBuilder.CreateIndex(
                name: "ix_edit_seats_token_hash",
                table: "edit_seats",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_edit_sessions_base_version_id",
                table: "edit_sessions",
                column: "base_version_id");

            migrationBuilder.CreateIndex(
                name: "ix_edit_sessions_document_id",
                table: "edit_sessions",
                column: "document_id",
                unique: true,
                filter: "state <> 3");

            migrationBuilder.CreateIndex(
                name: "ix_edit_sessions_version_id",
                table: "edit_sessions",
                column: "version_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "edit_seats");

            migrationBuilder.DropTable(
                name: "edit_sessions");
        }
    }
}
