using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class ListingOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_documents_space_id_folder_id",
                table: "documents");

            migrationBuilder.CreateIndex(
                name: "ix_documents_space_id_folder_id_updated_at_id",
                table: "documents",
                columns: new[] { "space_id", "folder_id", "updated_at", "id" },
                descending: new[] { false, false, true, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_documents_space_id_folder_id_updated_at_id",
                table: "documents");

            migrationBuilder.CreateIndex(
                name: "ix_documents_space_id_folder_id",
                table: "documents",
                columns: new[] { "space_id", "folder_id" });
        }
    }
}
