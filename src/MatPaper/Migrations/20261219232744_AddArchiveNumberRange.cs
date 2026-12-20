using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatPaper.Migrations
{
    /// <inheritdoc />
    public partial class AddArchiveNumberRange : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Document_ArchiveSerialNumber",
                table: "Document");

            migrationBuilder.AddColumn<string>(
                name: "ArchiveNumberPrefix",
                table: "Document",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Document_ArchiveNumberPrefix_ArchiveSerialNumber",
                table: "Document",
                columns: new[] { "ArchiveNumberPrefix", "ArchiveSerialNumber" },
                unique: true,
                filter: "\"ArchiveSerialNumber\" IS NOT NULL AND \"UpdateState\" <> 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Document_ArchiveNumberPrefix_ArchiveSerialNumber",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "ArchiveNumberPrefix",
                table: "Document");

            migrationBuilder.CreateIndex(
                name: "IX_Document_ArchiveSerialNumber",
                table: "Document",
                column: "ArchiveSerialNumber",
                unique: true,
                filter: "\"ArchiveSerialNumber\" IS NOT NULL AND \"UpdateState\" <> 0");
        }
    }
}
