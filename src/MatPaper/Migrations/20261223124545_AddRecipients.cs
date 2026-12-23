using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatPaper.Migrations
{
    /// <inheritdoc />
    public partial class AddRecipients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "RecipientId",
                table: "ImportGroup",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddressBlock",
                table: "Document",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsAutoFiled",
                table: "Document",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "RecipientId",
                table: "Document",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Recognition",
                table: "Document",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SourceDateUtc",
                table: "Document",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceFrom",
                table: "Document",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourcePath",
                table: "Document",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceSubject",
                table: "Document",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceTo",
                table: "Document",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Recipient",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    OtherNames = table.Column<string>(type: "text", nullable: true),
                    Address = table.Column<string>(type: "text", nullable: true),
                    VatIds = table.Column<string>(type: "text", nullable: true),
                    TaxNumbers = table.Column<string>(type: "text", nullable: true),
                    Ibans = table.Column<string>(type: "text", nullable: true),
                    CustomerNumbers = table.Column<string>(type: "text", nullable: true),
                    Emails = table.Column<string>(type: "text", nullable: true),
                    Notes = table.Column<string>(type: "text", nullable: true),
                    TagIds = table.Column<string>(type: "text", nullable: true),
                    ProjectId = table.Column<long>(type: "bigint", nullable: true),
                    StorageLocationId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateState = table.Column<int>(type: "integer", nullable: false),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreateUserId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Recipient", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Document_RecipientId",
                table: "Document",
                column: "RecipientId");

            migrationBuilder.AddForeignKey(
                name: "FK_Document_Recipient_RecipientId",
                table: "Document",
                column: "RecipientId",
                principalTable: "Recipient",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Document_Recipient_RecipientId",
                table: "Document");

            migrationBuilder.DropTable(
                name: "Recipient");

            migrationBuilder.DropIndex(
                name: "IX_Document_RecipientId",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "RecipientId",
                table: "ImportGroup");

            migrationBuilder.DropColumn(
                name: "AddressBlock",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "IsAutoFiled",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "RecipientId",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "Recognition",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "SourceDateUtc",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "SourceFrom",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "SourcePath",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "SourceSubject",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "SourceTo",
                table: "Document");
        }
    }
}
