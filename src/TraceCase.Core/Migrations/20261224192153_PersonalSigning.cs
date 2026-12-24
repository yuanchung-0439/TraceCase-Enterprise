using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class PersonalSigning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "extended_key",
                table: "renditions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "extended_sha256",
                table: "renditions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "extended_size",
                table: "renditions",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "long_term_at",
                table: "renditions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "tried_at",
                table: "renditions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "person_certificates",
                columns: table => new
                {
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    raw = table.Column<byte[]>(type: "bytea", nullable: false),
                    thumbprint = table.Column<string>(type: "text", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    not_after = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_person_certificates", x => x.person_id);
                    table.ForeignKey(
                        name: "fk_person_certificates_people_person_id",
                        column: x => x.person_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "personal_signatures",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    approval_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order = table.Column<int>(type: "integer", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    check_key = table.Column<string>(type: "text", nullable: true),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    key = table.Column<string>(type: "text", nullable: true),
                    sha256 = table.Column<string>(type: "text", nullable: true),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    thumbprint = table.Column<string>(type: "text", nullable: true),
                    signed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    time_stamped = table.Column<bool>(type: "boolean", nullable: false),
                    problem = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_personal_signatures", x => x.id);
                    table.ForeignKey(
                        name: "fk_personal_signatures_approvals_approval_id",
                        column: x => x.approval_id,
                        principalTable: "approvals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_personal_signatures_people_person_id",
                        column: x => x.person_id,
                        principalTable: "people",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_renditions_tried_at",
                table: "renditions",
                column: "tried_at",
                filter: "signed_at is not null and long_term_at is null");

            migrationBuilder.CreateIndex(
                name: "ix_person_certificates_thumbprint",
                table: "person_certificates",
                column: "thumbprint",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_personal_signatures_approval_id_order",
                table: "personal_signatures",
                columns: new[] { "approval_id", "order" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_personal_signatures_person_id",
                table: "personal_signatures",
                column: "person_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "person_certificates");

            migrationBuilder.DropTable(
                name: "personal_signatures");

            migrationBuilder.DropIndex(
                name: "ix_renditions_tried_at",
                table: "renditions");

            migrationBuilder.DropColumn(
                name: "extended_key",
                table: "renditions");

            migrationBuilder.DropColumn(
                name: "extended_sha256",
                table: "renditions");

            migrationBuilder.DropColumn(
                name: "extended_size",
                table: "renditions");

            migrationBuilder.DropColumn(
                name: "long_term_at",
                table: "renditions");

            migrationBuilder.DropColumn(
                name: "tried_at",
                table: "renditions");
        }
    }
}
