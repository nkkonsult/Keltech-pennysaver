using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Pennysaver.Core.Entities;
using Pennysaver.Core.PennyLane;
using Pennysaver.Core.Storage;
using Pennysaver.Worker.Tests.Infra;

namespace Pennysaver.Worker.Tests;

public class BackfillServiceTests : IDisposable
{
    private readonly Harnais _h = new();

    private static readonly byte[] FecContenu = Encoding.UTF8.GetBytes("JournalCode\tJournalLib\t…");
    private static readonly byte[] PdfContenu = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34]; // %PDF-1.4

    private const string UrlFec = "https://s3.pennylane.example/fec-export";

    public void Dispose() => _h.Dispose();

    /// <summary>Écriture avec (ou sans) pièce jointe.</summary>
    private static PlLedgerEntry Ecriture(long id, string? pieceNumber, bool avecPiece = true) =>
        new(id, new DateOnly(2023, 3, 15), $"Écriture {id}", avecPiece ? $"F-{id}" : null, pieceNumber, "VE",
            avecPiece ? new PlAttachment($"doc{id}.pdf", $"https://pj.pennylane.example/{id}") : null);

    private void ConfigurerExercice2023(string statutFinal = "ready")
    {
        var exercice = new PlFiscalYear(1, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31), "closed");
        _h.Firm.GetFiscalYearsAsync(100195, Arg.Any<CancellationToken>())
            .Returns(new List<PlFiscalYear> { exercice });
        _h.Firm.CreateFecExportAsync(100195, exercice.Start, exercice.Finish, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(42, "pending", null));
        _h.Firm.GetFecExportAsync(100195, 42, Arg.Any<CancellationToken>())
            .Returns(statutFinal == "ready"
                ? new PlFecExportJob(42, "ready", UrlFec)
                : new PlFecExportJob(42, statutFinal, null));
        _h.Firm.DownloadAsync(UrlFec, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(FecContenu)));
    }

    private void ConfigurerTelechargementPieces()
    {
        _h.Firm.DownloadAsync(Arg.Is<string>(u => u.StartsWith("https://pj.")), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(PdfContenu)));
    }

    [Fact]
    public async Task Backfill_nominal_fec_et_trois_pieces()
    {
        using var db = _h.Db.CreerContexte();
        var (_, cabinet, dossier) = _h.Semer(db);
        ConfigurerExercice2023();
        ConfigurerTelechargementPieces();

        // 2 pages (perPage = 2) : page 1 pleine (2 pièces), page 2 incomplète (1 pièce) → fin.
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 2, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(1, "P-1"), Ecriture(2, "P-2")], 3, 1, 2));
        _h.Firm.GetLedgerEntriesPageAsync(100195, 2, 2, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(3, null)], 3, 2, 2));

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new(PerPage: 2)));

        // FEC uploadé avec la clé exacte.
        var prefix = StorageKeys.DossierPrefix(cabinet.Nom, dossier.Nom, 100195);
        var cleFec = StorageKeys.Fec(prefix, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31));
        var objetFec = Assert.Single(_h.Objets, o => o.Cle == cleFec);
        Assert.Equal("text/plain", objetFec.ContentType);
        Assert.Equal(FecContenu, objetFec.Contenu);

        using var verif = _h.Db.CreerContexte();

        // 3 PieceIndex, sha256 = 64 hex minuscules (et la bonne valeur).
        var pieces = verif.PiecesIndex.Where(p => p.DossierId == dossier.Id).ToList();
        Assert.Equal(3, pieces.Count);
        var shaAttendu = Convert.ToHexStringLower(SHA256.HashData(PdfContenu));
        Assert.All(pieces, p =>
        {
            Assert.Matches(new Regex("^[0-9a-f]{64}$"), p.Sha256);
            Assert.Equal(shaAttendu, p.Sha256);
        });
        // PieceRef : piece_number, sinon l'id de l'écriture.
        Assert.Contains(pieces, p => p.PlLedgerEntryId == 3 && p.PieceRef == "3");
        Assert.Contains(_h.Objets, o => o.Cle == StorageKeys.Justificatif(prefix, "P-1", "F-1", null));

        // Checkpoints : fec:1 + ledger_entries à la page 2.
        Assert.NotNull(verif.Checkpoints.SingleOrDefault(c => c.DossierId == dossier.Id && c.Ressource == "fec:1"));
        var cpPages = verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "ledger_entries");
        Assert.Equal("2", cpPages.DernierCursor);

        // Manifest écrit.
        Assert.Contains(_h.Objets, o => o.Cle == StorageKeys.Manifest(prefix) && o.ContentType == "text/csv");

        // RunReport Ok, NbPieces = 3, volume = FEC + 3 PDF.
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Equal(3, report.NbPieces);
        Assert.Equal(FecContenu.Length + 3L * PdfContenu.Length, report.VolumeOctets);
        Assert.True(report.VolumeOctets > 0);
        Assert.NotNull(report.FinUtc);
        Assert.Null(report.Erreurs);

        // Clôture du dossier.
        var dossierVerif = verif.Dossiers.Single(d => d.Id == dossier.Id);
        Assert.True(dossierVerif.BackfillTermine);
        Assert.NotNull(dossierVerif.DernierBackfillUtc);
    }

    [Fact]
    public async Task Reprise_apres_echec_page2_repart_page2_sans_doublon()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        ConfigurerExercice2023();
        ConfigurerTelechargementPieces();

        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 2, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(1, "P-1"), Ecriture(2, "P-2")], 3, 1, 2));
        var page2Casse = true;
        _h.Firm.GetLedgerEntriesPageAsync(100195, 2, 2, Arg.Any<CancellationToken>())
            .Returns(ci => page2Casse
                ? Task.FromException<PlPage<PlLedgerEntry>>(new PennyLaneApiException(500, "panne réseau simulée"))
                : Task.FromResult(new PlPage<PlLedgerEntry>([Ecriture(3, "P-3")], 3, 2, 2)));

        // Run 1 : échec fatal en page 2 → RunReport Ko, checkpoint = page 1, aucune exception propagée.
        var service1 = _h.CreerBackfill(db);
        var reportId1 = await _h.ExecuterAvecTempsAsync(service1.RunAsync(dossier.Id, new(PerPage: 2)));

        using (var verif1 = _h.Db.CreerContexte())
        {
            var report1 = verif1.RunReports.Single(r => r.Id == reportId1);
            Assert.Equal(RunStatut.Ko, report1.Statut);
            Assert.Contains("panne réseau simulée", report1.Erreurs);
            Assert.Equal("1", verif1.Checkpoints
                .Single(c => c.DossierId == dossier.Id && c.Ressource == "ledger_entries").DernierCursor);
            Assert.Equal(2, verif1.PiecesIndex.Count(p => p.DossierId == dossier.Id));
        }

        // Run 2 : la page 2 répond → reprise page 2, pas de doublon, RunReport Ok.
        page2Casse = false;
        using var db2 = _h.Db.CreerContexte();
        var service2 = _h.CreerBackfill(db2);
        var reportId2 = await _h.ExecuterAvecTempsAsync(service2.RunAsync(dossier.Id, new(PerPage: 2)));

        // La page 1 n'a été demandée qu'au premier run (reprise directe en page 2).
        await _h.Firm.Received(1).GetLedgerEntriesPageAsync(100195, 1, 2, Arg.Any<CancellationToken>());
        // Le FEC (exercice clos déjà couvert) n'a pas été ré-exporté.
        await _h.Firm.Received(1).CreateFecExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());

        using var verif2 = _h.Db.CreerContexte();
        var pieces = verif2.PiecesIndex.Where(p => p.DossierId == dossier.Id).ToList();
        Assert.Equal(3, pieces.Count);
        Assert.Equal(3, pieces.Select(p => p.PlLedgerEntryId).Distinct().Count()); // AUCUN doublon
        Assert.Equal(RunStatut.Ok, verif2.RunReports.Single(r => r.Id == reportId2).Statut);
    }

    [Fact]
    public async Task Dedup_piece_preexistante_jamais_retelechargee()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        // Aucun exercice (défaut du harnais) → aucun téléchargement FEC : tout DownloadAsync serait une pièce.
        db.PiecesIndex.Add(new PieceIndex
        {
            DossierId = dossier.Id,
            PlLedgerEntryId = 7,
            PieceRef = "P-7",
            S3Key = "deja/present.pdf",
            Sha256 = new string('a', 64),
            Filename = "present.pdf",
        });
        db.SaveChanges();

        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(7, "P-7")], 1, 1, 1));

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        Assert.Equal(1, verif.PiecesIndex.Count(p => p.DossierId == dossier.Id));
        Assert.Equal(RunStatut.Ok, verif.RunReports.Single(r => r.Id == reportId).Statut);
    }

    [Fact]
    public async Task Poll_fec_pending_pending_ready_telecharge_une_fois()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        var exercice = new PlFiscalYear(1, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31), "closed");
        _h.Firm.GetFiscalYearsAsync(100195, Arg.Any<CancellationToken>())
            .Returns(new List<PlFiscalYear> { exercice });
        _h.Firm.CreateFecExportAsync(100195, exercice.Start, exercice.Finish, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(42, "pending", null));
        _h.Firm.GetFecExportAsync(100195, 42, Arg.Any<CancellationToken>())
            .Returns(
                new PlFecExportJob(42, "pending", null),
                new PlFecExportJob(42, "pending", null),
                new PlFecExportJob(42, "ready", UrlFec));
        _h.Firm.DownloadAsync(UrlFec, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(FecContenu)));

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.Received(3).GetFecExportAsync(100195, 42, Arg.Any<CancellationToken>());
        await _h.Firm.Received(1).DownloadAsync(UrlFec, Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        Assert.Equal(RunStatut.Ok, verif.RunReports.Single(r => r.Id == reportId).Statut);
    }

    [Fact]
    public async Task Poll_fec_statut_error_consigne_et_continue()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        ConfigurerExercice2023(statutFinal: "error");

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.DidNotReceive().DownloadAsync(UrlFec, Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut); // le run CONTINUE : erreur partielle consignée
        Assert.Contains("error", report.Erreurs);
        // Exercice non couvert → pas de checkpoint FEC ni de clôture du backfill.
        Assert.Null(verif.Checkpoints.SingleOrDefault(c => c.DossierId == dossier.Id && c.Ressource == "fec:1"));
        Assert.False(verif.Dossiers.Single(d => d.Id == dossier.Id).BackfillTermine);
    }

    [Fact]
    public async Task S3Config_manquant_runreport_ko_sans_exception()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db, avecS3: false);

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new()); // ne doit PAS lever

        _h.Storages.DidNotReceive().Create(Arg.Any<S3ConnectionSettings>());
        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ko, report.Statut);
        Assert.Contains("S3", report.Erreurs);
        Assert.Contains("AVEIA", report.Erreurs);
        Assert.NotNull(report.FinUtc);
    }
}
