using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Pennysaver.Core.Entities;
using Pennysaver.Core.PennyLane;
using Pennysaver.Worker.Tests.Infra;

namespace Pennysaver.Worker.Tests;

public class ChangelogServiceTests : IDisposable
{
    private readonly Harnais _h = new();
    private const string Lignes = PlChangelogRessources.LedgerEntryLines;
    private const string CleCheckpoint = "changelog:ledger_entry_lines";

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Deux_pages_checkpoint_final_et_resync_pieces()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);

        var t1 = Harnais.Depart - TimeSpan.FromHours(5);
        var t2 = Harnais.Depart - TimeSpan.FromHours(1);
        // 1re page : premier appel (curseur null, start_date posé) → has_more = true.
        _h.V2.GetChangelogPageAsync(100195, Lignes, Arg.Any<DateTimeOffset?>(), null, Arg.Any<CancellationToken>())
            .Returns(new PlChangelogPage([new PlChangelogItem(10, "insert", t1, t1, t1)], true, "cur1"));
        // 2e page : appel avec le curseur → has_more = false.
        _h.V2.GetChangelogPageAsync(100195, Lignes, null, "cur1", Arg.Any<CancellationToken>())
            .Returns(new PlChangelogPage([new PlChangelogItem(11, "update", t2, t2, t2)], false, "cur2"));

        var service = _h.CreerChangelog(db);
        var reportId = await service.RunAsync(dossier.Id);

        // 1er appel : start_date = now − 27 j (mur serveur à 28) et SANS curseur.
        await _h.V2.Received(1).GetChangelogPageAsync(100195, Lignes,
            Arg.Is<DateTimeOffset?>(d => d == Harnais.Depart - TimeSpan.FromDays(27)), null, Arg.Any<CancellationToken>());

        using var verif = _h.Db.CreerContexte();
        var checkpoint = verif.Checkpoints.Single(c => c.DossierId == dossier.Id && c.Ressource == CleCheckpoint);
        Assert.Equal("cur2", checkpoint.DernierCursor); // dernier next_cursor non nul
        Assert.Equal(t2, checkpoint.DernierProcessedAtUtc); // max processed_at vu
        Assert.True(verif.Dossiers.Single(d => d.Id == dossier.Id).ResyncPiecesRequis); // events lignes → resync
        Assert.Equal(RunStatut.Ok, verif.RunReports.Single(r => r.Id == reportId).Statut);
    }

    [Fact]
    public async Task Second_run_reprend_avec_cursor_et_sans_start_date()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);

        var t1 = Harnais.Depart - TimeSpan.FromHours(2);
        _h.V2.GetChangelogPageAsync(100195, Lignes, Arg.Any<DateTimeOffset?>(), null, Arg.Any<CancellationToken>())
            .Returns(new PlChangelogPage([new PlChangelogItem(10, "insert", t1, t1, t1)], false, "cur-final"));

        var service1 = _h.CreerChangelog(db);
        await service1.RunAsync(dossier.Id);

        // 2e run : reprise depuis le checkpoint.
        _h.V2.GetChangelogPageAsync(100195, Lignes, null, "cur-final", Arg.Any<CancellationToken>())
            .Returns(new PlChangelogPage([], false, null));
        using var db2 = _h.Db.CreerContexte();
        var service2 = _h.CreerChangelog(db2);
        await service2.RunAsync(dossier.Id);

        // Appel AVEC le curseur mémorisé et SANS start_date.
        await _h.V2.Received(1).GetChangelogPageAsync(100195, Lignes, null, "cur-final", Arg.Any<CancellationToken>());

        // next_cursor nul sur la dernière page → le curseur mémorisé est conservé.
        using var verif = _h.Db.CreerContexte();
        Assert.Equal("cur-final", verif.Checkpoints
            .Single(c => c.DossierId == dossier.Id && c.Ressource == CleCheckpoint).DernierCursor);
    }

    [Fact]
    public async Task Curseur_trop_ancien_422_reset_unique_avec_alerte()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        db.Checkpoints.Add(new Checkpoint
        {
            DossierId = dossier.Id,
            Ressource = CleCheckpoint,
            DernierCursor = "curseur-perime",
            DernierProcessedAtUtc = Harnais.Depart - TimeSpan.FromDays(35),
            UpdatedAtUtc = Harnais.Depart - TimeSpan.FromDays(35),
        });
        db.SaveChanges();

        // Reprise avec le vieux curseur → 422 « Start date is too old ».
        _h.V2.GetChangelogPageAsync(100195, Lignes, null, "curseur-perime", Arg.Any<CancellationToken>())
            .Returns<Task<PlChangelogPage>>(_ => Task.FromException<PlChangelogPage>(
                new PennyLaneApiException(422, "Start date is too old")));
        // Après reset : appel avec start_date (sans curseur) → OK.
        _h.V2.GetChangelogPageAsync(100195, Lignes, Arg.Is<DateTimeOffset?>(d => d.HasValue), null, Arg.Any<CancellationToken>())
            .Returns(new PlChangelogPage([], false, "curseur-neuf"));

        var service = _h.CreerChangelog(db);
        var reportId = await service.RunAsync(dossier.Id);

        // Nouvel appel avec start_date = now − 27 j exactement, curseur effacé.
        await _h.V2.Received(1).GetChangelogPageAsync(100195, Lignes,
            Arg.Is<DateTimeOffset?>(d => d == Harnais.Depart - TimeSpan.FromDays(27)), null, Arg.Any<CancellationToken>());

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Contains("Trou changelog", report.Erreurs); // alerte consignée
        // Checkpoint reconstruit avec le nouveau curseur.
        Assert.Equal("curseur-neuf", verif.Checkpoints
            .Single(c => c.DossierId == dossier.Id && c.Ressource == CleCheckpoint).DernierCursor);
    }

    [Fact]
    public async Task Has_more_sans_next_cursor_consigne_une_anomalie_et_stoppe()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);

        var t1 = Harnais.Depart - TimeSpan.FromHours(2);
        // Réponse incohérente (comportement API non prouvé) : has_more=true SANS next_cursor.
        _h.V2.GetChangelogPageAsync(100195, Lignes, Arg.Any<DateTimeOffset?>(), null, Arg.Any<CancellationToken>())
            .Returns(new PlChangelogPage([new PlChangelogItem(10, "insert", t1, t1, t1)], true, null));

        var service = _h.CreerChangelog(db);
        var reportId = await service.RunAsync(dossier.Id);

        // UNE seule requête pour cette ressource : pas de relance sans curseur ni start_date.
        await _h.V2.Received(1).GetChangelogPageAsync(100195, Lignes,
            Arg.Any<DateTimeOffset?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Contains("has_more", report.Erreurs); // anomalie de contrat consignée
        Assert.Contains("next_cursor", report.Erreurs);
        // Le checkpoint garde le dernier curseur valide (ici : aucun n'a jamais été reçu).
        Assert.Null(verif.Checkpoints
            .Single(c => c.DossierId == dossier.Id && c.Ressource == CleCheckpoint).DernierCursor);
    }

    [Fact]
    public async Task Timeout_http_sur_une_ressource_nest_pas_fatal()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);

        // Timeout HttpClient : TaskCanceledException SANS annulation du token → erreur PARTIELLE.
        _h.V2.GetChangelogPageAsync(100195, Lignes, Arg.Any<DateTimeOffset?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<PlChangelogPage>>(_ => Task.FromException<PlChangelogPage>(
                new TaskCanceledException("délai HttpClient dépassé (timeout)")));

        var service = _h.CreerChangelog(db);
        var reportId = await service.RunAsync(dossier.Id);

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut); // les 5 autres ressources ont abouti
        Assert.Contains(PlChangelogRessources.LedgerEntryLines, report.Erreurs);
    }

    [Fact]
    public async Task Rapport_ko_non_persistable_si_client_supprime_pendant_le_run()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);

        // Suppression du client (cascade dossier + RunReports + checkpoints) PENDANT le run.
        var suppressionFaite = false;
        _h.V2.GetChangelogPageAsync(100195, Arg.Any<string>(), Arg.Any<DateTimeOffset?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (!suppressionFaite)
                {
                    suppressionFaite = true;
                    using var db2 = _h.Db.CreerContexte();
                    db2.Clients.Remove(db2.Clients.Single());
                    db2.SaveChanges();
                }
                return new PlChangelogPage([], false, null);
            });

        var service = _h.CreerChangelog(db);
        var reportId = await service.RunAsync(dossier.Id); // ne doit PAS lever

        Assert.NotEqual(Guid.Empty, reportId);
        using var verif = _h.Db.CreerContexte();
        Assert.Empty(verif.RunReports); // rien à persister, sortie propre (l'erreur réelle est loguée)
    }

    [Fact]
    public async Task Suppression_consignee_dans_le_rapport()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);

        var t1 = Harnais.Depart - TimeSpan.FromHours(1);
        _h.V2.GetChangelogPageAsync(100195, Lignes, Arg.Any<DateTimeOffset?>(), null, Arg.Any<CancellationToken>())
            .Returns(new PlChangelogPage([new PlChangelogItem(99, "delete", t1, t1, t1)], false, "cur"));

        var service = _h.CreerChangelog(db);
        var reportId = await service.RunAsync(dossier.Id);

        using var verif = _h.Db.CreerContexte();
        var report = verif.RunReports.Single(r => r.Id == reportId);
        Assert.Equal(RunStatut.Ok, report.Statut);
        Assert.Contains("Suppression détectée", report.Erreurs);
        Assert.Contains("id de LIGNE", report.Erreurs); // note explicite : tombstone non mappable en V1
        // Un delete seul ne déclenche PAS le resync des pièces.
        Assert.False(verif.Dossiers.Single(d => d.Id == dossier.Id).ResyncPiecesRequis);
    }
}
