using Pennysaver.Core.Entities;
using Pennysaver.Core.Monitoring;
using Pennysaver.Worker.Tests.Infra;

namespace Pennysaver.Worker.Tests;

public class MonitoringQueriesTests : IDisposable
{
    private readonly Harnais _h = new();

    public void Dispose() => _h.Dispose();

    private void SemerCheckpointChangelog(Guid dossierId, TimeSpan age)
    {
        using var db = _h.Db.CreerContexte();
        db.Checkpoints.Add(new Checkpoint
        {
            DossierId = dossierId,
            Ressource = "changelog:ledger_entry_lines",
            DernierProcessedAtUtc = Harnais.Depart - age,
            UpdatedAtUtc = Harnais.Depart - age,
        });
        db.SaveChanges();
    }

    private void SemerRun(Guid dossierId, RunType type, RunStatut statut, TimeSpan anciennete,
        long volume = 0, string? erreurs = null)
    {
        using var db = _h.Db.CreerContexte();
        db.RunReports.Add(new RunReport
        {
            DossierId = dossierId,
            Type = type,
            Statut = statut,
            DebutUtc = Harnais.Depart - anciennete,
            FinUtc = Harnais.Depart - anciennete + TimeSpan.FromMinutes(5),
            VolumeOctets = volume,
            Erreurs = erreurs,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Rouge_a_29_jours_de_trou_changelog()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointChangelog(dossier.Id, TimeSpan.FromDays(29));
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ok, TimeSpan.FromDays(29));

        var etat = Assert.Single(await _h.CreerMonitoring(db).GetEtatsAsync());
        Assert.Equal(AlerteNiveau.Rouge, etat.Alerte);
        Assert.Contains("irrécupérable", etat.AlerteMessage);
        Assert.Contains("re-backfill", etat.AlerteMessage);
    }

    [Fact]
    public async Task Orange_a_22_jours_de_trou_changelog()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointChangelog(dossier.Id, TimeSpan.FromDays(22));
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ok, TimeSpan.FromDays(22));

        var etat = Assert.Single(await _h.CreerMonitoring(db).GetEtatsAsync());
        Assert.Equal(AlerteNiveau.Orange, etat.Alerte);
        Assert.Contains("changelog", etat.AlerteMessage);
    }

    [Fact]
    public async Task Orange_sur_deux_echecs_consecutifs()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointChangelog(dossier.Id, TimeSpan.FromDays(1));
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ok, TimeSpan.FromDays(3), volume: 1000);
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ko, TimeSpan.FromDays(2), erreurs: "erreur 1");
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ko, TimeSpan.FromDays(1), erreurs: "erreur 2");

        var etat = Assert.Single(await _h.CreerMonitoring(db).GetEtatsAsync());
        Assert.Equal(2, etat.EchecsConsecutifs);
        Assert.Equal(AlerteNiveau.Orange, etat.Alerte);
        Assert.Contains("échec", etat.AlerteMessage);
        Assert.Equal(RunStatut.Ko, etat.DernierRunStatut);
        Assert.Equal(RunType.Diff, etat.DernierRunType);
    }

    [Fact]
    public async Task Aucune_alerte_dossier_sain_et_volumetrie_correcte()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointChangelog(dossier.Id, TimeSpan.FromDays(1));
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ok, TimeSpan.FromDays(2), volume: 5000);
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ok, TimeSpan.FromDays(1), volume: 200);
        db.PiecesIndex.AddRange(
            new PieceIndex { DossierId = dossier.Id, PlLedgerEntryId = 1, PieceRef = "P-1", S3Key = "a", Sha256 = new string('a', 64), Filename = "a.pdf" },
            new PieceIndex { DossierId = dossier.Id, PlLedgerEntryId = 2, PieceRef = "P-2", S3Key = "b", Sha256 = new string('b', 64), Filename = "b.pdf" });
        db.SaveChanges();

        var etat = Assert.Single(await _h.CreerMonitoring(db).GetEtatsAsync());
        Assert.Equal(AlerteNiveau.Aucune, etat.Alerte);
        Assert.Null(etat.AlerteMessage);
        Assert.Equal(0, etat.EchecsConsecutifs);
        Assert.Equal(2, etat.NbPieces);
        Assert.Equal(5200, etat.VolumeOctets); // somme des runs Ok uniquement
        Assert.Equal(Harnais.Depart - TimeSpan.FromDays(1), etat.DernierChangelogUtc);
    }

    [Fact]
    public async Task Orange_si_backfill_jamais_lance_sur_dossier_actif()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointChangelog(dossier.Id, TimeSpan.FromDays(1));

        var etat = Assert.Single(await _h.CreerMonitoring(db).GetEtatsAsync());
        Assert.Equal(AlerteNiveau.Orange, etat.Alerte);
        Assert.Contains("Backfill jamais lancé", etat.AlerteMessage);
    }

    [Fact]
    public async Task Un_echec_puis_un_ok_reinitialise_la_serie()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointChangelog(dossier.Id, TimeSpan.FromDays(1));
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ko, TimeSpan.FromDays(3), erreurs: "vieille erreur");
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ok, TimeSpan.FromDays(2));

        var etat = Assert.Single(await _h.CreerMonitoring(db).GetEtatsAsync());
        Assert.Equal(0, etat.EchecsConsecutifs);
        Assert.Equal(AlerteNiveau.Aucune, etat.Alerte);
    }

    [Fact]
    public async Task Erreurs_recentes_antichronologiques_et_bornees()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ko, TimeSpan.FromDays(3), erreurs: "erreur ancienne");
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ok, TimeSpan.FromDays(2), erreurs: "erreur partielle");
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ko, TimeSpan.FromDays(1), erreurs: "erreur récente");
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ok, TimeSpan.FromHours(1)); // sain : exclu

        var erreurs = await _h.CreerMonitoring(db).GetErreursRecentesAsync(max: 2);
        Assert.Equal(2, erreurs.Count);
        Assert.Equal("erreur récente", erreurs[0].Message);
        Assert.Equal("erreur partielle", erreurs[1].Message);
        Assert.Equal("Dossier Démo", erreurs[0].DossierNom);
        Assert.Equal("AVEIA", erreurs[0].ClientNom);
    }
}
