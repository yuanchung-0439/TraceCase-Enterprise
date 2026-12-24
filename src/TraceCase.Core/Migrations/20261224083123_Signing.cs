using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class Signing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "approval_id",
                table: "jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "company_signature",
                table: "approvals",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "problem",
                table: "approvals",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "renditions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    approval_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    pages = table.Column<int>(type: "integer", nullable: false),
                    changes = table.Column<int>(type: "integer", nullable: true),
                    signatures = table.Column<int>(type: "integer", nullable: false),
                    folder = table.Column<string>(type: "text", nullable: false),
                    prepared_key = table.Column<string>(type: "text", nullable: true),
                    seal_before = table.Column<int>(type: "integer", nullable: false),
                    seal_after = table.Column<int>(type: "integer", nullable: false),
                    signed_key = table.Column<string>(type: "text", nullable: true),
                    signed_sha256 = table.Column<string>(type: "text", nullable: true),
                    signed_size = table.Column<long>(type: "bigint", nullable: false),
                    certificate_thumbprint = table.Column<string>(type: "text", nullable: true),
                    signed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_renditions", x => x.id);
                    table.ForeignKey(
                        name: "fk_renditions_approvals_approval_id",
                        column: x => x.approval_id,
                        principalTable: "approvals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_renditions_versions_version_id",
                        column: x => x.version_id,
                        principalTable: "versions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_jobs_approval_id",
                table: "jobs",
                column: "approval_id");

            migrationBuilder.CreateIndex(
                name: "ix_renditions_approval_id",
                table: "renditions",
                column: "approval_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_renditions_version_id",
                table: "renditions",
                column: "version_id");

            migrationBuilder.AddForeignKey(
                name: "fk_jobs_approvals_approval_id",
                table: "jobs",
                column: "approval_id",
                principalTable: "approvals",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_jobs_approvals_approval_id",
                table: "jobs");

            migrationBuilder.DropTable(
                name: "renditions");

            migrationBuilder.DropIndex(
                name: "ix_jobs_approval_id",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "approval_id",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "company_signature",
                table: "approvals");

            migrationBuilder.DropColumn(
                name: "problem",
                table: "approvals");
        }
    }
}
