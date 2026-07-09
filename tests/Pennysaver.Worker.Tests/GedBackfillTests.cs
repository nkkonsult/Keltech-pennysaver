using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NSubstitute;
using Pennysaver.Core.Entities;
using Pennysaver.Core.PennyLane;
using Pennysaver.Core.Storage;
using Pennysaver.Worker.Tests.Infra;

namespace Pennysaver.Worker.Tests;

/// <summary>GED PennyLane (dms/files, docs/03 §9) : balayage curseur avec reprise mi-balayage,
/// dédup (DossierId, PlFileId) + updated_at, manifest CSV, activable par client (SauvegarderGed).</summary>
public class GedBackfillTests : IDisposable
{
    private readonly Harnais _h = new();

    private static readonly byte[] GedContenu = Encoding.UTF8.GetBytes("%PDF-1.4 contenu GED d'origine");
    private static readonly byte[] PdfContenu = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34]; // %PDF-1.4
    private static readonly DateTimeOffset MajInitiale = new(2026, 1, 15, 8, 0, 0, TimeSpan.Zero);

    public void Dispose() => _h.Dispose();

    private static string ShaHex(byte[] contenu) => Convert.ToHexStringLower(SHA256.HashData(contenu));

    private static string Url(long id) => $"https://ged.pennylane.example/{id}";

    /// <summary>Fichier DMS tel que renvoyé par l'API (path = arborescence d'origine).</summary>
    private static PlDmsFile Fichier(long id, string nom, string chemin = "/Dossier annuel/Exercice 2021", DateTimeOffset? maj = null) =>
        new(id, nom, chemin, 10, Url(id), MajInitiale.AddDays(-1), maj ?? MajInitiale);

    private void ConfigurerTelechargementGed() =>
        _h.Firm.DownloadAsync(Arg.Is<string>(u => u.StartsWith("https://ged.")), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(GedContenu)));

    private void SemerLigneGed(Guid dossierId, long plFileId, string sha256, DateTimeOffset? plUpdatedAt,
        string s3Key = "ancienne/cle.pdf", string nom = "vieux.pdf", string chemin = "/Ancien")
    {
        using var db = _h.Db.CreerContexte();
        db.GedIndexes.Add(new GedIndex
        {
            DossierId = dossierId,
            PlFileId = plFileId,
            Nom = nom,
            Chemin = chemin,
            S3Key = s3Key,
            Sha256 = sha256,
            TailleOctets = 123,
            PlUpdatedAtUtc = plUpdatedAt,
            SauvegardeLeUtc = Harnais.Depart.AddDays(-30),
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Ged_nominal_deux_pages_index_manifest_et_checkpoint_final()
    {
        using var db = _h.Db.CreerContexte();
        var (_, cabinet, dossier) = _h.Semer(db);
        ConfigurerTelechargementGed();
        // 2 pages de balayage : page 1 (curseur null) → next_cursor, page 2 → fin.
        _h.Firm.GetDmsFilesPageAsync(100195, null, 100, Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>([Fichier(1, "bilan.pdf"), Fichier(2, "notes.txt")], true, "CUR-1"));
        _h.Firm.GetDmsFilesPageAsync(100195, "CUR-1", 100, Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>([Fichier(3, "annexe.xlsx", chemin: "/Divers")], false, null));

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        // 3 lignes GedIndex, sha256 = 64 hex minuscules (et la bonne valeur), tous champs remplis.
        using var verif = _h.Db.CreerContexte();
        var lignes = verif.GedIndexes.Where(g => g.DossierId == dossier.Id).OrderBy(g => g.PlFileId).ToList();
        Assert.Equal(3, lignes.Count);
        Assert.All(lignes, l =>
        {
            Assert.Matches(new Regex("^[0-9a-f]{64}$"), l.Sha256);
            Assert.Equal(ShaHex(GedContenu), l.Sha256);
            Assert.Equal(GedContenu.Length, l.TailleOctets);
            Assert.Equal(MajInitiale, l.PlUpdatedAtUtc);
        });
        Assert.Equal("bilan.pdf", lignes[0].Nom);
        Assert.Equal("/Dossier annuel/Exercice 2021", lignes[0].Chemin);

        // Objets uploadés : clé miroir de l'arborescence, content-type déduit de l'extension de la clé.
        var prefix = StorageKeys.DossierPrefix(cabinet.Nom, dossier.Nom, 100195);
        var cle1 = StorageKeys.Ged(prefix, "/Dossier annuel/Exercice 2021", "bilan.pdf", 1, Url(1));
        var cle2 = StorageKeys.Ged(prefix, "/Dossier annuel/Exercice 2021", "notes.txt", 2, Url(2));
        var cle3 = StorageKeys.Ged(prefix, "/Divers", "annexe.xlsx", 3, Url(3));
        Assert.Contains(_h.Objets, o => o.Cle == cle1 && o.ContentType == "application/pdf");
        Assert.Contains(_h.Objets, o => o.Cle == cle2 && o.ContentType == "text/plain");
        Assert.Contains(_h.Objets, o => o.Cle == cle3
            && o.ContentType == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        Assert.Equal(lignes.Select(l => l.S3Key).Order(), new[] { cle1, cle2, cle3 }.Order());

        // Manifest GED réécrit en fin de balayage.
        var manifest = Assert.Single(_h.Objets, o => o.Cle == StorageKeys.GedManifest(prefix));
        Assert.Equal("text/csv", manifest.ContentType);
        var csv = Encoding.UTF8.GetString(manifest.Contenu);
        Assert.StartsWith("pl_file_id,nom,chemin_ged,s3_key,sha256,taille_octets,pl_updated_at", csv);
        Assert.Contains("bilan.pdf", csv);
        Assert.Contains(ShaHex(GedContenu), csv);
        Assert.Equal(4, csv.TrimEnd('\r', '\n').Split('\n').Length); // entête + 3 lignes

        // Checkpoint final : balayage COMPLET → DernierCursor null + DernierProcessedAtUtc = now.
        var cp = verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "ged");
        Assert.Null(cp.DernierCursor);
        Assert.Equal(Harnais.Depart, cp.DernierProcessedAtUtc);

        // Fichiers GED comptés dans NbPieces et VolumeOctets du RunReport.
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Null(report.Erreurs);
        Assert.Equal(3, report.NbPieces);
        Assert.Equal(3L * GedContenu.Length, report.VolumeOctets);
    }

    [Fact]
    public async Task Ged_reprise_mi_balayage_repart_du_curseur_memorise()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        ConfigurerTelechargementGed();
        _h.Firm.GetDmsFilesPageAsync(100195, null, 100, Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>([Fichier(1, "a.pdf"), Fichier(2, "b.pdf")], true, "CUR-1"));
        var page2Cassee = true;
        _h.Firm.GetDmsFilesPageAsync(100195, "CUR-1", 100, Arg.Any<CancellationToken>())
            .Returns(_ => page2Cassee
                ? Task.FromException<PlCursorPage<PlDmsFile>>(new PennyLaneApiException(500, "panne réseau simulée"))
                : Task.FromResult(new PlCursorPage<PlDmsFile>([Fichier(3, "c.pdf")], false, null)));

        // Run 1 : échec fatal en page 2 → Ko ; le checkpoint garde le curseur de la page 1 TRAITÉE.
        var service1 = _h.CreerBackfill(db);
        var reportId1 = await service1.RunAsync(dossier.Id, new());
        using (var verif1 = _h.Db.CreerContexte())
        {
            var report1 = verif1.RunReports.Single(r => r.Id == reportId1);
            Assert.Equal(RunStatut.Ko, report1.Statut);
            Assert.Contains("panne réseau simulée", report1.Erreurs);
            Assert.Equal("CUR-1", verif1.Checkpoints
                .Single(c => c.DossierId == dossier.Id && c.Ressource == "ged").DernierCursor);
            Assert.Equal(2, verif1.GedIndexes.Count(g => g.DossierId == dossier.Id));
        }

        // Run 2 : reprise DIRECTE au curseur mémorisé, pas de doublon, balayage soldé.
        page2Cassee = false;
        using var db2 = _h.Db.CreerContexte();
        var service2 = _h.CreerBackfill(db2);
        var reportId2 = await service2.RunAsync(dossier.Id, new());

        // La page 1 (curseur null) n'a été demandée qu'au premier run.
        await _h.Firm.Received(1).GetDmsFilesPageAsync(100195, null, 100, Arg.Any<CancellationToken>());
        using var verif2 = _h.Db.CreerContexte();
        var lignes = verif2.GedIndexes.Where(g => g.DossierId == dossier.Id).ToList();
        Assert.Equal(3, lignes.Count);
        Assert.Equal(3, lignes.Select(l => l.PlFileId).Distinct().Count()); // AUCUN doublon
        var cp = verif2.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == "ged");
        Assert.Null(cp.DernierCursor);
        Assert.NotNull(cp.DernierProcessedAtUtc);
        Assert.Equal(RunStatut.Ok, verif2.RunReports.Single(r => r.Id == reportId2).Statut);
    }

    [Fact]
    public async Task Ged_updated_at_inchange_aucun_telechargement()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerLigneGed(dossier.Id, 7, new string('a', 64), MajInitiale, s3Key: "deja/present.pdf");
        ConfigurerTelechargementGed();
        _h.Firm.GetDmsFilesPageAsync(100195, null, 100, Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>([Fichier(7, "bilan.pdf", maj: MajInitiale)], false, null));

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        // updated_at inchangé → AUCUN téléchargement (ni FEC ni pièce dans ce scénario : tout
        // DownloadAsync serait un fichier GED).
        await _h.Firm.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        using var verif = _h.Db.CreerContexte();
        var ligne = Assert.Single(verif.GedIndexes.Where(g => g.DossierId == dossier.Id));
        Assert.Equal("deja/present.pdf", ligne.S3Key); // ligne intacte
        Assert.Equal(new string('a', 64), ligne.Sha256);
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Equal(0, report.NbPieces);
        Assert.Equal(0, report.VolumeOctets);
    }

    [Fact]
    public async Task Ged_updated_at_change_sha_identique_pas_de_reupload()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        // Sha en base = sha du contenu re-téléchargé : seul updated_at a bougé côté PennyLane.
        SemerLigneGed(dossier.Id, 7, ShaHex(GedContenu), MajInitiale, s3Key: "deja/present.pdf");
        ConfigurerTelechargementGed();
        var nouvelleMaj = MajInitiale.AddDays(2);
        _h.Firm.GetDmsFilesPageAsync(100195, null, 100, Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>([Fichier(7, "bilan.pdf", maj: nouvelleMaj)], false, null));

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        // Le fichier EST re-téléchargé (détection de remplacement)…
        await _h.Firm.Received(1).DownloadAsync(Url(7), Arg.Any<CancellationToken>());
        // … mais sha identique → aucun re-put : seul le repère updated_at est réaligné.
        Assert.DoesNotContain(_h.Objets, o => o.Cle.Contains("/ged/"));
        using var verif = _h.Db.CreerContexte();
        var ligne = Assert.Single(verif.GedIndexes.Where(g => g.DossierId == dossier.Id));
        Assert.Equal("deja/present.pdf", ligne.S3Key);
        Assert.Equal(nouvelleMaj, ligne.PlUpdatedAtUtc);
        Assert.Equal(Harnais.Depart.AddDays(-30), ligne.SauvegardeLeUtc); // pas de nouvelle sauvegarde
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Equal(0, report.NbPieces);
    }

    [Fact]
    public async Task Ged_fichier_remplace_sha_different_nouveau_put_et_ligne_a_jour()
    {
        using var db = _h.Db.CreerContexte();
        var (_, cabinet, dossier) = _h.Semer(db);
        SemerLigneGed(dossier.Id, 7, new string('a', 64), MajInitiale); // sha de l'ANCIENNE version
        var contenuRemplace = Encoding.UTF8.GetBytes("%PDF-1.7 version corrigée du document GED");
        var nouvelleMaj = MajInitiale.AddDays(2);
        _h.Firm.GetDmsFilesPageAsync(100195, null, 100, Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>(
                [Fichier(7, "nouveau.pdf", chemin: "/Dossier annuel/Exercice 2021", maj: nouvelleMaj)], false, null));
        _h.Firm.DownloadAsync(Url(7), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(contenuRemplace)));

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        // Nouvel upload sous la clé RECALCULÉE (le nom a changé ; l'ancien objet S3 est conservé, WORM).
        var prefix = StorageKeys.DossierPrefix(cabinet.Nom, dossier.Nom, 100195);
        var cleAttendue = StorageKeys.Ged(prefix, "/Dossier annuel/Exercice 2021", "nouveau.pdf", 7, Url(7));
        Assert.Contains(_h.Objets, o => o.Cle == cleAttendue && o.ContentType == "application/pdf"
                                        && o.Contenu.SequenceEqual(contenuRemplace));

        using var verif = _h.Db.CreerContexte();
        var ligne = Assert.Single(verif.GedIndexes.Where(g => g.DossierId == dossier.Id));
        Assert.Equal(cleAttendue, ligne.S3Key);
        Assert.Equal(ShaHex(contenuRemplace), ligne.Sha256);
        Assert.Equal("nouveau.pdf", ligne.Nom);
        Assert.Equal("/Dossier annuel/Exercice 2021", ligne.Chemin);
        Assert.Equal(contenuRemplace.Length, ligne.TailleOctets);
        Assert.Equal(nouvelleMaj, ligne.PlUpdatedAtUtc);
        Assert.Equal(Harnais.Depart, ligne.SauvegardeLeUtc);
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Equal(1, report.NbPieces);
        Assert.Equal(contenuRemplace.Length, report.VolumeOctets);
    }

    [Fact]
    public async Task Ged_fichier_vide_rejete_sans_ecriture()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        _h.Firm.GetDmsFilesPageAsync(100195, null, 100, Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>([Fichier(1, "vide.pdf")], false, null));
        _h.Firm.DownloadAsync(Url(1), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream())); // contenu vide

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut); // erreur PARTIELLE, le run continue
        Assert.Contains("vide", report.Erreurs);
        // Ni S3 ni index : le prochain balayage retentera naturellement (pas de ligne GedIndex).
        Assert.DoesNotContain(_h.Objets, o => o.Cle.Contains("/ged/"));
        Assert.Empty(verif.GedIndexes.Where(g => g.DossierId == dossier.Id));
        // Les échecs GED n'affectent PAS ResyncPiecesRequis (mécanisme réservé aux pièces).
        Assert.False(verif.Dossiers.Single(d => d.Id == dossier.Id).ResyncPiecesRequis);
    }

    [Fact]
    public async Task SauvegarderGed_false_aucun_appel_dms()
    {
        using var db = _h.Db.CreerContexte();
        var (client, _, dossier) = _h.Semer(db);
        client.SauvegarderGed = false;
        db.SaveChanges();

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        // AUCUN appel API du bloc GED, ni manifest GED.
        await _h.Firm.DidNotReceive().GetDmsFilesPageAsync(Arg.Any<long>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _h.Firm.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain(_h.Objets, o => o.Cle.EndsWith("ged_index.csv"));

        using var verif = _h.Db.CreerContexte();
        Assert.Equal(RunStatut.Ok, verif.RunReports.Single(r => r.Id == reportId).Statut);
        Assert.Null(verif.Checkpoints.SingleOrDefault(c => c.DossierId == dossier.Id && c.Ressource == "ged"));
    }

    [Fact]
    public async Task Comptage_runreport_additionne_justificatifs_et_ged()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        // 1 justificatif + 2 fichiers GED (aucun exercice : pas de FEC/AGL dans ce scénario).
        _h.Firm.GetLedgerEntriesPageAsync(100195, 1, 100, Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>(
                [new PlLedgerEntry(1, new DateOnly(2023, 3, 15), "Écriture 1", "F-1", "P-1", "VE",
                    new PlAttachment("doc1.pdf", "https://pj.pennylane.example/1"))], 1, 1, 1));
        _h.Firm.DownloadAsync("https://pj.pennylane.example/1", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream>(new MemoryStream(PdfContenu)));
        ConfigurerTelechargementGed();
        _h.Firm.GetDmsFilesPageAsync(100195, null, 100, Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>([Fichier(10, "a.pdf"), Fichier(11, "b.pdf")], false, null));

        var service = _h.CreerBackfill(db);
        var reportId = await service.RunAsync(dossier.Id, new());

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Equal(3, report.NbPieces); // 1 justificatif + 2 fichiers GED
        Assert.Equal(PdfContenu.Length + 2L * GedContenu.Length, report.VolumeOctets);
    }
}
