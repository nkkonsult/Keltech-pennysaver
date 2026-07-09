using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pennysaver.Data.Migrations
{
    /// <inheritdoc />
    public partial class GedEtGrandLivre : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SauvegarderGed",
                table: "Clients",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "SauvegarderGrandLivre",
                table: "Clients",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "GedIndexes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DossierId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlFileId = table.Column<long>(type: "bigint", nullable: false),
                    Nom = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Chemin = table.Column<string>(type: "text", nullable: false),
                    S3Key = table.Column<string>(type: "text", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TailleOctets = table.Column<long>(type: "bigint", nullable: false),
                    PlUpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SauvegardeLeUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GedIndexes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GedIndexes_Dossiers_DossierId",
                        column: x => x.DossierId,
                        principalTable: "Dossiers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GedIndexes_DossierId_PlFileId",
                table: "GedIndexes",
                columns: new[] { "DossierId", "PlFileId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GedIndexes");

            migrationBuilder.DropColumn(
                name: "SauvegarderGed",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "SauvegarderGrandLivre",
                table: "Clients");
        }
    }
}
