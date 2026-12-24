using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TraceCase.Core.Migrations
{
    /// <inheritdoc />
    public partial class Reviews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "review_note",
                table: "versions",
                type: "text",
                nullable: true);

            // Finds a name by any part of it.
            migrationBuilder.Sql("""
                create extension if not exists pg_trgm;
                create index ix_documents_name_search on documents using gin (name gin_trgm_ops);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("drop index ix_documents_name_search;");
            migrationBuilder.DropColumn(
                name: "review_note",
                table: "versions");
        }
    }
}
