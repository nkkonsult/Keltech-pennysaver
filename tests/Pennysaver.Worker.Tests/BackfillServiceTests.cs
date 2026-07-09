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
    private static readonly byte[] XlsxContenu = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00]; // PK\x03\x04…

    private const string UrlFec = "https://s3.pennylane.example/fec-export";
    private const string UrlAgl = "https://s3.pennylane.example/agl-export";

    private static string ShaHex(byte[] contenu) => Convert.ToHexStringLower(SHA256.HashData(contenu));

    public void Dispose() => _h.Dispose();

    /// <summary>Écriture avec (ou sans) pièce jointe. Filename par défaut : doc{id}.pdf.</summary>
    private static PlLedgerEntry Ecriture(long id, string? pieceNumber, bool avecPiece = true, string? fichier = null) =>
        new(id, new DateOnly(2023, 3, 15), $"Écriture {id}", avecPiece ? $"F-{id}" : null, pieceNumber, "VE",
            avecPiece ? new PlAttachment(fichier ?? $"doc{id}.pdf", $"https://pj.pennylane.example/{id}") : null);

    private void ConfigurerExercice2023(string statutFinal = "ready", string statutExercice = "closed")
    {
        var exercice = new PlFiscalYear(1, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31), statutExercice);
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
        // Grand livre analytique (activé par défaut sur le client) : job asynchrone prêt d'emblée.
        _h.Firm.CreateAglExportAsync(100195, exercice.Start, exercice.Finish, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(77, "pending", null));
        _h.Firm.GetAglExportAsync(100195, 77, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(77, "ready", UrlAgl));
        _h.Firm.DownloadAsync(UrlAgl, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(XlsxContenu)));
    }

    private void ConfigurerTelechargementPieces()
    {
        _h.Firm.DownloadAsync(Arg.Is<string>(u => u.StartsWith("https://pj.")), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(PdfContenu)));
    }

    private void SemerCheckpointFec(Guid dossierId, string? dernierCursor, TimeSpan age)
    {
        using var db = _h.Db.CreerContexte();
        db.Checkpoints.Add(new Checkpoint
        {
            DossierId = dossierId,
            Ressource = "fec:1",
            DernierCursor = dernierCursor,
            DernierProcessedAtUtc = Harnais.Depart - age,
            UpdatedAtUtc = Harnais.Depart - age,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Backfill_nominal_fec_et_trois_pieces()
    {
        using var db = _h.Db.CreerContexte();
        var (_, cabinet, dossier) = _h.Semer(db);
        ConfigurerExercice2023();
        ConfigurerTelechargementPieces();

        // 2 pages (perPage = 2) : page 1 pleine (2 pièces, dont un scan jpg), page 2 incomplète (1 pièce) → fin.
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 2, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(1, "P-1"), Ecriture(2, "P-2", fichier: "scan2.jpg")], 3, 1, 2));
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
        var shaAttendu = ShaHex(PdfContenu);
        Assert.All(pieces, p =>
        {
            Assert.Matches(new Regex("^[0-9a-f]{64}$"), p.Sha256);
            Assert.Equal(shaAttendu, p.Sha256);
        });
        // PieceRef : piece_number, sinon l'id de l'écriture.
        Assert.Contains(pieces, p => p.PlLedgerEntryId == 3 && p.PieceRef == "3");
        // Clé = {PieceRef}__{invoice}__{plLedgerEntryId}{ext du filename} ; Content-Type suivant le fichier.
        Assert.Contains(_h.Objets, o => o.Cle == StorageKeys.Justificatif(prefix, "P-1", "F-1", 1, "doc1.pdf")
                                        && o.ContentType == "application/pdf");
        Assert.Contains(_h.Objets, o => o.Cle == StorageKeys.Justificatif(prefix, "P-2", "F-2", 2, "scan2.jpg")
                                        && o.ContentType == "image/jpeg");

        // Checkpoints : fec:1 porte « {statut}|{sha256} » du fichier exporté ; ledger_entries à la page 2.
        var cpFec = verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "fec:1");
        Assert.Equal($"closed|{ShaHex(FecContenu)}", cpFec.DernierCursor);
        var cpPages = verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "ledger_entries");
        Assert.Equal("2", cpPages.DernierCursor);

        // Manifest écrit.
        Assert.Contains(_h.Objets, o => o.Cle == StorageKeys.Manifest(prefix) && o.ContentType == "text/csv");

        // RunReport Ok, NbPieces = 3, volume = FEC + 3 PDF + grand livre analytique (flag par défaut).
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Equal(3, report.NbPieces);
        Assert.Equal(FecContenu.Length + 3L * PdfContenu.Length + XlsxContenu.Length, report.VolumeOctets);
        Assert.True(report.VolumeOctets > 0);
        Assert.NotNull(report.FinUtc);
        Assert.Null(report.Erreurs);

        // Clôture du dossier (aucun échec de pièce → pas de resync).
        var dossierVerif = verif.Dossiers.Single(d => d.Id == dossier.Id);
        Assert.True(dossierVerif.BackfillTermine);
        Assert.NotNull(dossierVerif.DernierBackfillUtc);
        Assert.False(dossierVerif.ResyncPiecesRequis);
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
        // Le FEC (exercice clos exporté clos) n'a pas été ré-exporté.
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
        var (client, _, dossier) = _h.Semer(db);
        // Test focalisé sur le poll FEC : le grand livre analytique est désactivé pour ce client.
        client.SauvegarderGrandLivre = false;
        db.SaveChanges();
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

    // ----- Finding 1 : cycle de vie du FEC (transition open→closed, sha persisté) -----

    [Fact]
    public async Task Fec_exporte_ouvert_puis_cloture_est_reexporte()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        // Exporté hier quand l'exercice était encore OUVERT ; il est CLOS aujourd'hui :
        // les écritures de clôture manquent → ré-export malgré la fraîcheur du checkpoint.
        SemerCheckpointFec(dossier.Id, "open|" + new string('0', 64), TimeSpan.FromDays(1));
        ConfigurerExercice2023(); // statut « closed » désormais
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([], 0, 1, 1));

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.Received(1).CreateFecExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        Assert.Equal(RunStatut.Ok, verif.RunReports.Single(r => r.Id == reportId).Statut);
        // Le checkpoint mémorise le NOUVEAU statut et le sha256 du fichier ré-exporté.
        Assert.Equal($"closed|{ShaHex(FecContenu)}",
            verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "fec:1").DernierCursor);
    }

    [Fact]
    public async Task Fec_clos_deja_exporte_clos_jamais_reexporte()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        // Exporté APRÈS clôture (statut mémorisé « closed »), même très ancien : figé pour de bon.
        var cursorFige = "closed|" + new string('b', 64);
        SemerCheckpointFec(dossier.Id, cursorFige, TimeSpan.FromDays(100));
        ConfigurerExercice2023();

        var service = _h.CreerBackfill(db);
        await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.DidNotReceive().CreateFecExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        Assert.Equal(cursorFige,
            verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "fec:1").DernierCursor);
    }

    [Fact]
    public async Task Fec_checkpoint_legacy_sur_exercice_clos_reexporte_une_seule_fois()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        // Checkpoint ancien format (DernierCursor null, sans statut) : on ne sait pas si l'export
        // a eu lieu avant ou après la clôture → ré-export une dernière fois, puis skip définitif.
        SemerCheckpointFec(dossier.Id, dernierCursor: null, TimeSpan.FromDays(1));
        ConfigurerExercice2023();

        var service1 = _h.CreerBackfill(db);
        await _h.ExecuterAvecTempsAsync(service1.RunAsync(dossier.Id, new()));
        await _h.Firm.Received(1).CreateFecExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());

        using (var verif = _h.Db.CreerContexte())
        {
            Assert.Equal($"closed|{ShaHex(FecContenu)}",
                verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "fec:1").DernierCursor);
        }

        // Second run : le statut mémorisé est « closed » → plus jamais ré-exporté.
        using var db2 = _h.Db.CreerContexte();
        var service2 = _h.CreerBackfill(db2);
        await _h.ExecuterAvecTempsAsync(service2.RunAsync(dossier.Id, new()));
        await _h.Firm.Received(1).CreateFecExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Fec_exercice_ouvert_recent_saute()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointFec(dossier.Id, "open|" + new string('c', 64), TimeSpan.FromDays(10));
        ConfigurerExercice2023(statutExercice: "open");

        var service = _h.CreerBackfill(db);
        await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.DidNotReceive().CreateFecExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Fec_exercice_ouvert_perime_reexporte()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointFec(dossier.Id, "open|" + new string('c', 64), TimeSpan.FromDays(35));
        ConfigurerExercice2023(statutExercice: "open");

        var service = _h.CreerBackfill(db);
        await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.Received(1).CreateFecExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        Assert.Equal($"open|{ShaHex(FecContenu)}",
            verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "fec:1").DernierCursor);
    }

    // ----- Finding 2 : timeout HttpClient (TaskCanceledException, token NON annulé) ≠ annulation -----

    [Fact]
    public async Task Timeout_http_sur_une_piece_consigne_et_continue()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(1, "P-1"), Ecriture(2, "P-2")], 2, 1, 1));
        ConfigurerTelechargementPieces();
        // Timeout HttpClient : TaskCanceledException SANS annulation du token.
        _h.Firm.DownloadAsync("https://pj.pennylane.example/1", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<Stream>(new TaskCanceledException("délai HttpClient dépassé (timeout)")));

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut); // le run CONTINUE, pas d'échec fatal
        Assert.Contains("écriture 1", report.Erreurs);
        // La pièce suivante a bien été traitée.
        var piece = Assert.Single(verif.PiecesIndex.Where(p => p.DossierId == dossier.Id));
        Assert.Equal(2, piece.PlLedgerEntryId);
    }

    // ----- Finding 3 : une pièce en échec maintient ResyncPiecesRequis (retentative nocturne) -----

    [Fact]
    public async Task Echec_de_piece_maintient_resync_puis_run_propre_le_leve()
    {
        using var db = _h.Db.CreerContexte();
        var (_, cabinet, dossier) = _h.Semer(db);
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(1, "P-1"), Ecriture(2, "P-2")], 2, 1, 1));
        ConfigurerTelechargementPieces();
        var piece2Cassee = true;
        _h.Firm.DownloadAsync("https://pj.pennylane.example/2", Arg.Any<CancellationToken>())
            .Returns(_ => piece2Cassee
                ? Task.FromException<Stream>(new IOException("panne transitoire"))
                : Task.FromResult<Stream>(new MemoryStream(PdfContenu)));

        // Run 1 : la pièce 2 échoue → run Ok mais ResyncPiecesRequis reste levé.
        var service1 = _h.CreerBackfill(db);
        var reportId1 = await service1.RunAsync(dossier.Id, new());
        using (var verif1 = _h.Db.CreerContexte())
        {
            Assert.Equal(RunStatut.Ok, verif1.RunReports.Single(r => r.Id == reportId1).Statut);
            Assert.True(verif1.Dossiers.Single(d => d.Id == dossier.Id).ResyncPiecesRequis);
            Assert.Equal(1, verif1.PiecesIndex.Count(p => p.DossierId == dossier.Id));
        }

        // Run 2 : plus d'échec → la pièce manquante est récupérée et le flag retombe.
        piece2Cassee = false;
        using var db2 = _h.Db.CreerContexte();
        var service2 = _h.CreerBackfill(db2);
        var reportId2 = await service2.RunAsync(dossier.Id, new());

        using var verif2 = _h.Db.CreerContexte();
        Assert.Equal(RunStatut.Ok, verif2.RunReports.Single(r => r.Id == reportId2).Statut);
        Assert.False(verif2.Dossiers.Single(d => d.Id == dossier.Id).ResyncPiecesRequis);
        Assert.Equal(2, verif2.PiecesIndex.Count(p => p.DossierId == dossier.Id));
        // La pièce 1 (inchangée, sha identique) n'a PAS été re-uploadée au run 2.
        var prefix = StorageKeys.DossierPrefix(cabinet.Nom, dossier.Nom, 100195);
        var clePiece1 = StorageKeys.Justificatif(prefix, "P-1", "F-1", 1, "doc1.pdf");
        Assert.Single(_h.Objets, o => o.Cle == clePiece1);
    }

    // ----- Finding 4 : resync = re-balayage réel (pièces REMPLACÉES détectées par sha) -----

    [Fact]
    public async Task Resync_piece_remplacee_reuploadee_et_index_mis_a_jour()
    {
        using var db = _h.Db.CreerContexte();
        var (_, cabinet, dossier) = _h.Semer(db);
        var contenuRemplace = Encoding.UTF8.GetBytes("%PDF-1.7 version corrigée de la pièce");
        db.PiecesIndex.Add(new PieceIndex
        {
            DossierId = dossier.Id,
            PlLedgerEntryId = 7,
            PieceRef = "P-7",
            InvoiceNumber = "F-7",
            S3Key = "ancienne/cle.pdf",
            Sha256 = new string('a', 64), // sha de l'ANCIENNE version
            Filename = "vieux.pdf",
        });
        dossier.ResyncPiecesRequis = true; // posé par la passe changelog (event update)
        db.SaveChanges();

        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(7, "P-7")], 1, 1, 1));
        _h.Firm.DownloadAsync("https://pj.pennylane.example/7", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(contenuRemplace)));

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        // Nouvel upload sous la clé RECALCULÉE (l'ancien objet S3 est conservé, WORM).
        var prefix = StorageKeys.DossierPrefix(cabinet.Nom, dossier.Nom, 100195);
        var cleAttendue = StorageKeys.Justificatif(prefix, "P-7", "F-7", 7, "doc7.pdf");
        Assert.Contains(_h.Objets, o => o.Cle == cleAttendue && o.ContentType == "application/pdf"
                                        && o.Contenu.SequenceEqual(contenuRemplace));

        using var verif = _h.Db.CreerContexte();
        var piece = Assert.Single(verif.PiecesIndex.Where(p => p.DossierId == dossier.Id));
        Assert.Equal(cleAttendue, piece.S3Key);
        Assert.Equal(ShaHex(contenuRemplace), piece.Sha256);
        Assert.Equal("doc7.pdf", piece.Filename);
        Assert.Equal(RunStatut.Ok, verif.RunReports.Single(r => r.Id == reportId).Statut);
        Assert.False(verif.Dossiers.Single(d => d.Id == dossier.Id).ResyncPiecesRequis); // resync soldé
    }

    [Fact]
    public async Task Resync_piece_identique_retelechargee_mais_pas_reuploadee()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        db.PiecesIndex.Add(new PieceIndex
        {
            DossierId = dossier.Id,
            PlLedgerEntryId = 7,
            PieceRef = "P-7",
            S3Key = "deja/present.pdf",
            Sha256 = ShaHex(PdfContenu), // sha IDENTIQUE au contenu re-téléchargé
            Filename = "present.pdf",
        });
        dossier.ResyncPiecesRequis = true;
        db.SaveChanges();

        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(7, "P-7")], 1, 1, 1));
        ConfigurerTelechargementPieces();

        var service = _h.CreerBackfill(db);
        await service.RunAsync(dossier.Id, new());

        // Resync : la pièce EST re-téléchargée (détection de remplacement)…
        await _h.Firm.Received(1).DownloadAsync("https://pj.pennylane.example/7", Arg.Any<CancellationToken>());
        // … mais sha identique → aucun upload de justificatif, index intact.
        Assert.DoesNotContain(_h.Objets, o => o.Cle.Contains("/justificatifs/"));
        using var verif = _h.Db.CreerContexte();
        var piece = Assert.Single(verif.PiecesIndex.Where(p => p.DossierId == dossier.Id));
        Assert.Equal("deja/present.pdf", piece.S3Key);
        Assert.False(verif.Dossiers.Single(d => d.Id == dossier.Id).ResyncPiecesRequis);
    }

    // ----- Finding 5 : plafond de taille (pas d'OOM), streaming compté -----

    [Fact]
    public async Task Fichier_au_dela_du_plafond_consigne_sans_upload()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        ConfigurerExercice2023(); // FEC : flux seekable (25 octets) → refus AVANT bufferisation
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(1, "P-1")], 1, 1, 1));
        // Pièce : flux NON seekable (longueur inconnue) → interruption PENDANT la copie.
        _h.Firm.DownloadAsync("https://pj.pennylane.example/1", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new FluxNonSeekable(PdfContenu)));

        var service = _h.CreerBackfill(db, new WorkerOptions { MaxTailleFichierOctets = 4 });
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut); // le run CONTINUE
        Assert.Contains("volumineux", report.Erreurs);
        // AUCUNE écriture partielle : ni FEC, ni justificatif, ni index, ni checkpoint FEC.
        Assert.DoesNotContain(_h.Objets, o => o.Cle.Contains("/justificatifs/") || o.Cle.Contains("fec_"));
        Assert.Empty(verif.PiecesIndex.Where(p => p.DossierId == dossier.Id));
        Assert.Null(verif.Checkpoints.SingleOrDefault(c => c.DossierId == dossier.Id && c.Ressource == "fec:1"));
        Assert.True(verif.Dossiers.Single(d => d.Id == dossier.Id).ResyncPiecesRequis); // pièce à retenter
    }

    // ----- Finding 6 : contenu vide = erreur consignée, rien d'écrit (réparable) -----

    [Fact]
    public async Task Contenu_vide_piece_et_fec_consignes_sans_ecriture()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        ConfigurerExercice2023();
        _h.Firm.DownloadAsync(UrlFec, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream())); // FEC vide
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([Ecriture(1, "P-1")], 1, 1, 1));
        _h.Firm.DownloadAsync("https://pj.pennylane.example/1", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream())); // pièce vide

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Contains("vide", report.Erreurs);
        // Rien d'écrit : la dédup/le checkpoint ne rendront PAS le vide définitif.
        Assert.DoesNotContain(_h.Objets, o => o.Cle.Contains("/justificatifs/") || o.Cle.Contains("fec_"));
        Assert.Empty(verif.PiecesIndex.Where(p => p.DossierId == dossier.Id));
        Assert.Null(verif.Checkpoints.SingleOrDefault(c => c.DossierId == dossier.Id && c.Ressource == "fec:1"));
        var dossierVerif = verif.Dossiers.Single(d => d.Id == dossier.Id);
        Assert.False(dossierVerif.BackfillTermine); // exercice non couvert
        Assert.True(dossierVerif.ResyncPiecesRequis); // pièce à retenter
    }

    // ----- Finding 7 : URLs présignées d'une page périmables (> 20 min) → re-fetch de la page -----

    [Fact]
    public async Task Page_perimee_urls_rafraichies_avant_telechargement()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);

        PlLedgerEntry EcritureUrl(long id, string url) =>
            new(id, new DateOnly(2023, 3, 15), $"Écriture {id}", $"F-{id}", $"P-{id}", "VE",
                new PlAttachment($"doc{id}.pdf", url));

        // 1er fetch : 3 pièces. Re-fetch (URLs fraîches) : la pièce 3 a DISPARU de la page.
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(new PlPage<PlLedgerEntry>(
                    [Ecriture(1, "P-1"), Ecriture(2, "P-2"), Ecriture(3, "P-3")], 3, 1, 1)),
                Task.FromResult(new PlPage<PlLedgerEntry>(
                    [EcritureUrl(1, "https://pj.pennylane.example/1-frais"), EcritureUrl(2, "https://pj.pennylane.example/2-frais")], 2, 1, 1)));
        ConfigurerTelechargementPieces();
        // Le téléchargement de la pièce 1 « dure » 25 minutes → la page dépasse les 20 min.
        _h.Firm.DownloadAsync("https://pj.pennylane.example/1", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _h.Temps.Advance(TimeSpan.FromMinutes(25));
                return Task.FromResult<Stream>(new MemoryStream(PdfContenu));
            });

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        // La MÊME page a été re-demandée une 2e fois pour rafraîchir les URLs.
        await _h.Firm.Received(2).GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>());
        // La pièce 2 a été téléchargée via l'URL FRAÎCHE, pas l'URL périmée.
        await _h.Firm.Received(1).DownloadAsync("https://pj.pennylane.example/2-frais", Arg.Any<CancellationToken>());
        await _h.Firm.DidNotReceive().DownloadAsync("https://pj.pennylane.example/2", Arg.Any<CancellationToken>());

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Contains("écriture 3", report.Erreurs); // absente du re-fetch → consignée
        Assert.Equal(new long[] { 1, 2 },
            verif.PiecesIndex.Where(p => p.DossierId == dossier.Id).Select(p => p.PlLedgerEntryId).OrderBy(x => x).ToArray());
    }

    // ----- Finding 11 : RunReport supprimé pendant le run (cascade client) → sortie propre -----

    [Fact]
    public async Task Rapport_ko_non_persistable_si_client_supprime_pendant_le_run()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        _h.Firm.GetFiscalYearsAsync(100195, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Suppression du client (cascade dossier + RunReports) PENDANT le run, puis panne.
                using (var db2 = _h.Db.CreerContexte())
                {
                    db2.Clients.Remove(db2.Clients.Single());
                    db2.SaveChanges();
                }
                return Task.FromException<IReadOnlyList<PlFiscalYear>>(
                    new PennyLaneApiException(500, "panne pendant la suppression"));
            });

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new()); // ne doit PAS lever

        Assert.NotEqual(Guid.Empty, reportId);
        using var verif = _h.Db.CreerContexte();
        Assert.Empty(verif.RunReports); // rien à persister : l'erreur réelle n'est pas masquée par un crash EF
    }

    /// <summary>Flux de longueur inconnue (CanSeek=false) : force le comptage PENDANT la copie.</summary>
    private sealed class FluxNonSeekable(byte[] donnees) : MemoryStream(donnees)
    {
        public override bool CanSeek => false;
    }
}
