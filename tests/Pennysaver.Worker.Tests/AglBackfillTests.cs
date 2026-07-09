using System.Security.Cryptography;
using System.Text;
using NSubstitute;
using Pennysaver.Core.Entities;
using Pennysaver.Core.PennyLane;
using Pennysaver.Core.Storage;
using Pennysaver.Worker.Tests.Infra;

namespace Pennysaver.Worker.Tests;

/// <summary>Grand livre analytique (docs/03 §9) : export xlsx par exercice, même cycle de vie que
/// le FEC (checkpoint agl:{fyId} « {statut}|{sha256} », skip clos/clos, ré-export open→closed,
/// refresh 30 j si ouvert), activable par client (SauvegarderGrandLivre).</summary>
public class AglBackfillTests : IDisposable
{
    private readonly Harnais _h = new();

    private static readonly byte[] FecContenu = Encoding.UTF8.GetBytes("JournalCode\tJournalLib\t…");
    private static readonly byte[] XlsxContenu = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00]; // PK\x03\x04…

    private const string UrlFec = "https://s3.pennylane.example/fec-export";
    private const string UrlAgl = "https://s3.pennylane.example/agl-export";
    private const string ContentTypeXlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public void Dispose() => _h.Dispose();

    private static string ShaHex(byte[] contenu) => Convert.ToHexStringLower(SHA256.HashData(contenu));

    /// <summary>Exercice 2023 avec FEC (job 42) et grand livre analytique (job 77) prêts.</summary>
    private PlFiscalYear ConfigurerExercice2023(string statutExercice = "closed")
    {
        var exercice = new PlFiscalYear(1, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31), statutExercice);
        _h.Firm.GetFiscalYearsAsync(100195, Arg.Any<CancellationToken>())
            .Returns(new List<PlFiscalYear> { exercice });
        _h.Firm.CreateFecExportAsync(100195, exercice.Start, exercice.Finish, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(42, "pending", null));
        _h.Firm.GetFecExportAsync(100195, 42, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(42, "ready", UrlFec));
        _h.Firm.DownloadAsync(UrlFec, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(FecContenu)));
        _h.Firm.CreateAglExportAsync(100195, exercice.Start, exercice.Finish, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(77, "pending", null));
        _h.Firm.GetAglExportAsync(100195, 77, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(77, "ready", UrlAgl));
        _h.Firm.DownloadAsync(UrlAgl, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(XlsxContenu)));
        return exercice;
    }

    private void SemerCheckpoint(Guid dossierId, string ressource, string? dernierCursor, TimeSpan age)
    {
        using var db = _h.Db.CreerContexte();
        db.Checkpoints.Add(new Checkpoint
        {
            DossierId = dossierId,
            Ressource = ressource,
            DernierCursor = dernierCursor,
            DernierProcessedAtUtc = Harnais.Depart - age,
            UpdatedAtUtc = Harnais.Depart - age,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Agl_nominal_checkpoint_cle_et_content_type_xlsx()
    {
        using var db = _h.Db.CreerContexte();
        var (_, cabinet, dossier) = _h.Semer(db);
        ConfigurerExercice2023();

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        // Objet xlsx uploadé sous la clé exacte, avec le content-type openxml sheet.
        var prefix = StorageKeys.DossierPrefix(cabinet.Nom, dossier.Nom, 100195);
        var cle = StorageKeys.GrandLivre(prefix, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31));
        Assert.EndsWith(".xlsx", cle);
        var objet = Assert.Single(_h.Objets, o => o.Cle == cle);
        Assert.Equal(ContentTypeXlsx, objet.ContentType);
        Assert.Equal(XlsxContenu, objet.Contenu);

        using var verif = _h.Db.CreerContexte();
        // Checkpoint agl:1 : même sémantique « {statut}|{sha256} » que le FEC.
        var cp = verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "agl:1");
        Assert.Equal($"closed|{ShaHex(XlsxContenu)}", cp.DernierCursor);

        // Volume compté dans le RunReport ; le grand livre n'est PAS une « pièce ».
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Null(report.Erreurs);
        Assert.Equal(0, report.NbPieces);
        Assert.Equal(FecContenu.Length + (long)XlsxContenu.Length, report.VolumeOctets);
    }

    [Fact]
    public async Task Agl_exporte_ouvert_puis_cloture_est_reexporte()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        // AGL exporté hier quand l'exercice était OUVERT ; il est CLOS aujourd'hui → ré-export
        // malgré la fraîcheur. (FEC déjà figé clos pour isoler le comportement AGL.)
        SemerCheckpoint(dossier.Id, "agl:1", "open|" + new string('0', 64), TimeSpan.FromDays(1));
        SemerCheckpoint(dossier.Id, "fec:1", "closed|" + new string('b', 64), TimeSpan.FromDays(1));
        ConfigurerExercice2023(); // statut « closed » désormais

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.Received(1).CreateAglExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        Assert.Equal(RunStatut.Ok, verif.RunReports.Single(r => r.Id == reportId).Statut);
        // Le checkpoint mémorise le NOUVEAU statut et le sha256 du fichier ré-exporté.
        Assert.Equal($"closed|{ShaHex(XlsxContenu)}",
            verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "agl:1").DernierCursor);
    }

    [Fact]
    public async Task Agl_clos_deja_exporte_clos_jamais_reexporte()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        var cursorFige = "closed|" + new string('b', 64);
        SemerCheckpoint(dossier.Id, "agl:1", cursorFige, TimeSpan.FromDays(100));
        ConfigurerExercice2023();

        var service = _h.CreerBackfill(db);
        await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.DidNotReceive().CreateAglExportAsync(Arg.Any<long>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        Assert.Equal(cursorFige,
            verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "agl:1").DernierCursor);
    }

    [Fact]
    public async Task Agl_exercice_ouvert_recent_saute()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpoint(dossier.Id, "agl:1", "open|" + new string('c', 64), TimeSpan.FromDays(10));
        ConfigurerExercice2023(statutExercice: "open");

        var service = _h.CreerBackfill(db);
        await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        await _h.Firm.DidNotReceive().CreateAglExportAsync(Arg.Any<long>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Agl_echec_un_exercice_erreur_partielle_l_exercice_suivant_continue()
    {
        using var db = _h.Db.CreerContexte();
        var (_, cabinet, dossier) = _h.Semer(db);
        var ex2022 = new PlFiscalYear(1, new DateOnly(2022, 1, 1), new DateOnly(2022, 12, 31), "closed");
        var ex2023 = new PlFiscalYear(2, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31), "closed");
        _h.Firm.GetFiscalYearsAsync(100195, Arg.Any<CancellationToken>())
            .Returns(new List<PlFiscalYear> { ex2022, ex2023 });
        // FEC prêt d'emblée pour les deux exercices (hors sujet ici).
        _h.Firm.CreateFecExportAsync(100195, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(42, "ready", UrlFec));
        _h.Firm.DownloadAsync(UrlFec, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(FecContenu)));
        // AGL 2022 : échec dès la création du job ; AGL 2023 : prêt d'emblée.
        _h.Firm.CreateAglExportAsync(100195, ex2022.Start, ex2022.Finish, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PlFecExportJob>(new PennyLaneApiException(500, "panne AGL simulée")));
        _h.Firm.CreateAglExportAsync(100195, ex2023.Start, ex2023.Finish, Arg.Any<CancellationToken>())
            .Returns(new PlFecExportJob(78, "ready", UrlAgl));
        _h.Firm.DownloadAsync(UrlAgl, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(XlsxContenu)));

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        // L'échec de 2022 est consigné, 2023 est quand même exporté : le run reste Ok.
        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Contains("2022", report.Erreurs);
        Assert.Contains("panne AGL simulée", report.Erreurs);

        var prefix = StorageKeys.DossierPrefix(cabinet.Nom, dossier.Nom, 100195);
        Assert.DoesNotContain(_h.Objets, o => o.Cle == StorageKeys.GrandLivre(prefix, ex2022.Start, ex2022.Finish));
        Assert.Contains(_h.Objets, o => o.Cle == StorageKeys.GrandLivre(prefix, ex2023.Start, ex2023.Finish));

        // Pas de checkpoint pour l'exercice en échec (il sera retenté), checkpoint posé pour 2023.
        Assert.Null(verif.Checkpoints.SingleOrDefault(c => c.DossierId == dossier.Id && c.Ressource == "agl:1"));
        Assert.Equal($"closed|{ShaHex(XlsxContenu)}",
            verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "agl:2").DernierCursor);
    }

    [Fact]
    public async Task SauvegarderGrandLivre_false_aucun_appel_agl()
    {
        using var db = _h.Db.CreerContexte();
        var (client, _, dossier) = _h.Semer(db);
        client.SauvegarderGrandLivre = false;
        db.SaveChanges();
        ConfigurerExercice2023();

        var service = _h.CreerBackfill(db);
        var reportId = await _h.ExecuterAvecTempsAsync(service.RunAsync(dossier.Id, new()));

        // AUCUN appel API du bloc grand livre — le FEC, lui, reste exporté.
        await _h.Firm.DidNotReceive().CreateAglExportAsync(Arg.Any<long>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        await _h.Firm.DidNotReceive().GetAglExportAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _h.Firm.DidNotReceive().DownloadAsync(UrlAgl, Arg.Any<CancellationToken>());
        Assert.DoesNotContain(_h.Objets, o => o.Cle.Contains("grand_livre"));
        Assert.Contains(_h.Objets, o => o.Cle.Contains("fec_"));

        using var verif = _h.Db.CreerContexte();
        Assert.Equal(RunStatut.Ok, verif.RunReports.Single(r => r.Id == reportId).Statut);
        Assert.Null(verif.Checkpoints.SingleOrDefault(c => c.DossierId == dossier.Id && c.Ressource == "agl:1"));
    }
}
