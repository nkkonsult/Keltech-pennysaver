using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pennysaver.Data.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Clients",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Nom = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Actif = table.Column<bool>(type: "boolean", nullable: false),
                    CreeLeUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Clients", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Cabinets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    Nom = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    TokenChiffre = table.Column<byte[]>(type: "bytea", nullable: false),
                    Actif = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Cabinets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Cabinets_Clients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "Clients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "S3Configs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    Endpoint = table.Column<string>(type: "text", nullable: false),
                    Region = table.Column<string>(type: "text", nullable: false),
                    Bucket = table.Column<string>(type: "text", nullable: false),
                    AccessKeyChiffre = table.Column<byte[]>(type: "bytea", nullable: false),
                    SecretChiffre = table.Column<byte[]>(type: "bytea", nullable: false),
                    PathStyle = table.Column<bool>(type: "boolean", nullable: false),
                    RetentionJours = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_S3Configs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_S3Configs_Clients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "Clients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Dossiers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CabinetId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlCompanyId = table.Column<long>(type: "bigint", nullable: false),
                    Nom = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Actif = table.Column<bool>(type: "boolean", nullable: false),
                    DernierBackfillUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    BackfillTermine = table.Column<bool>(type: "boolean", nullable: false),
                    ResyncPiecesRequis = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dossiers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Dossiers_Cabinets_CabinetId",
                        column: x => x.CabinetId,
                        principalTable: "Cabinets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Checkpoints",
                columns: table => new
                {
                    DossierId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ressource = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    DernierProcessedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DernierCursor = table.Column<string>(type: "text", nullable: true),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Checkpoints", x => new { x.DossierId, x.Ressource });
                    table.ForeignKey(
                        name: "FK_Checkpoints_Dossiers_DossierId",
                        column: x => x.DossierId,
                        principalTable: "Dossiers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PiecesIndex",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DossierId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlLedgerEntryId = table.Column<long>(type: "bigint", nullable: false),
                    PieceRef = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    InvoiceNumber = table.Column<string>(type: "text", nullable: true),
                    EcritureNum = table.Column<string>(type: "text", nullable: true),
                    Date = table.Column<DateOnly>(type: "date", nullable: true),
                    Journal = table.Column<string>(type: "text", nullable: true),
                    Tiers = table.Column<string>(type: "text", nullable: true),
                    Montant = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    S3Key = table.Column<string>(type: "text", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Filename = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PiecesIndex", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PiecesIndex_Dossiers_DossierId",
                        column: x => x.DossierId,
                        principalTable: "Dossiers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RunReports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DossierId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DebutUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Statut = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    NbPieces = table.Column<int>(type: "integer", nullable: false),
                    VolumeOctets = table.Column<long>(type: "bigint", nullable: false),
                    Erreurs = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunReports", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunReports_Dossiers_DossierId",
                        column: x => x.DossierId,
                        principalTable: "Dossiers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Cabinets_ClientId",
                table: "Cabinets",
                column: "ClientId");

            migrationBuilder.CreateIndex(
                name: "IX_Dossiers_CabinetId_PlCompanyId",
                table: "Dossiers",
                columns: new[] { "CabinetId", "PlCompanyId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PiecesIndex_DossierId_PlLedgerEntryId",
                table: "PiecesIndex",
                columns: new[] { "DossierId", "PlLedgerEntryId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RunReports_DossierId_DebutUtc",
                table: "RunReports",
                columns: new[] { "DossierId", "DebutUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_S3Configs_ClientId",
                table: "S3Configs",
                column: "ClientId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Checkpoints");

            migrationBuilder.DropTable(
                name: "PiecesIndex");

            migrationBuilder.DropTable(
                name: "RunReports");

            migrationBuilder.DropTable(
                name: "S3Configs");

            migrationBuilder.DropTable(
                name: "Dossiers");

            migrationBuilder.DropTable(
                name: "Cabinets");

            migrationBuilder.DropTable(
                name: "Clients");
        }
    }
}
