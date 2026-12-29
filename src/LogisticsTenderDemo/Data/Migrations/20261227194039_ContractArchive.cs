using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LogisticsTenderDemo.Data.Migrations
{
    /// <inheritdoc />
    public partial class ContractArchive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ArchiveName",
                table: "Contracts",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArchivedAtUtc",
                table: "Contracts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Contracts_NotArchived",
                table: "Contracts",
                column: "Status",
                filter: "\"ArchiveName\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Contracts_NotArchived",
                table: "Contracts");

            migrationBuilder.DropColumn(
                name: "ArchiveName",
                table: "Contracts");

            migrationBuilder.DropColumn(
                name: "ArchivedAtUtc",
                table: "Contracts");
        }
    }
}
