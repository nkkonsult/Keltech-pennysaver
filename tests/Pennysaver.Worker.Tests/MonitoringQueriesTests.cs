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

        var etat = Assert.Single(await _h.CreerMonitoring().GetEtatsAsync());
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

        var etat = Assert.Single(await _h.CreerMonitoring().GetEtatsAsync());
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

        var etat = Assert.Single(await _h.CreerMonitoring().GetEtatsAsync());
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

        var etat = Assert.Single(await _h.CreerMonitoring().GetEtatsAsync());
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

        var etat = Assert.Single(await _h.CreerMonitoring().GetEtatsAsync());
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

        var etat = Assert.Single(await _h.CreerMonitoring().GetEtatsAsync());
        Assert.Equal(0, etat.EchecsConsecutifs);
        Assert.Equal(AlerteNiveau.Aucune, etat.Alerte);
    }

    [Fact]
    public async Task Ressource_sans_event_ne_masque_pas_un_curseur_perime()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        // Ressource A : curseur périmé (dernier event il y a 25 j) ; ressource B : JAMAIS d'event
        // (DernierProcessedAtUtc null) mais UpdatedAtUtc bumpé cette nuit par la passe.
        db.Checkpoints.AddRange(
            new Checkpoint
            {
                DossierId = dossier.Id,
                Ressource = "changelog:ledger_entry_lines",
                DernierProcessedAtUtc = Harnais.Depart - TimeSpan.FromDays(25),
                UpdatedAtUtc = Harnais.Depart,
            },
            new Checkpoint
            {
                DossierId = dossier.Id,
                Ressource = "changelog:customers",
                DernierProcessedAtUtc = null,
                UpdatedAtUtc = Harnais.Depart,
            });
        db.SaveChanges();
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ok, TimeSpan.FromDays(1));

        var etat = Assert.Single(await _h.CreerMonitoring().GetEtatsAsync());
        // Fraîcheur = MIN des ressources : la ressource sans event (fallback ≈ maintenant)
        // ne masque plus la ressource en retard de 25 jours → alerte Orange (> 21 j).
        Assert.Equal(Harnais.Depart - TimeSpan.FromDays(25), etat.DernierChangelogUtc);
        Assert.Equal(AlerteNiveau.Orange, etat.Alerte);
        Assert.Contains("changelog", etat.AlerteMessage);
    }

    [Fact]
    public async Task Runs_de_plus_de_90_jours_hors_fenetre_detat()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerCheckpointChangelog(dossier.Id, TimeSpan.FromDays(1));
        // Hors fenêtre (90 j) : ignorés pour volume/échecs consécutifs — mais le backfill
        // d'il y a 100 jours compte toujours pour « backfill jamais lancé ».
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ok, TimeSpan.FromDays(100), volume: 7777);
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ko, TimeSpan.FromDays(95), erreurs: "vieille panne");
        // Dans la fenêtre :
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ok, TimeSpan.FromDays(1), volume: 200);

        var etat = Assert.Single(await _h.CreerMonitoring().GetEtatsAsync());
        Assert.Equal(200, etat.VolumeOctets); // fenêtre glissante : le volume ancien est exclu
        Assert.Equal(0, etat.EchecsConsecutifs);
        Assert.Equal(Harnais.Depart - TimeSpan.FromDays(1), etat.DernierRunUtc);
        Assert.Equal(AlerteNiveau.Aucune, etat.Alerte); // pas de faux « Backfill jamais lancé »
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

        var erreurs = await _h.CreerMonitoring().GetErreursRecentesAsync(max: 2);
        Assert.Equal(2, erreurs.Count);
        Assert.Equal("erreur récente", erreurs[0].Message);
        Assert.Equal("erreur partielle", erreurs[1].Message);
        Assert.Equal("Dossier Démo", erreurs[0].DossierNom);
        Assert.Equal("AVEIA", erreurs[0].ClientNom);
    }

    [Fact]
    public async Task Activite_recente_tous_statuts_antichronologique_et_bornee()
    {
        using var db = _h.Db.CreerContexte();
        var (_, _, dossier) = _h.Semer(db);
        SemerRun(dossier.Id, RunType.Backfill, RunStatut.Ok, TimeSpan.FromDays(3), volume: 5000);
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ko, TimeSpan.FromDays(2), erreurs: "panne");
        SemerRun(dossier.Id, RunType.Diff, RunStatut.Ok, TimeSpan.FromDays(1), volume: 200);

        var activite = await _h.CreerMonitoring().GetActiviteRecenteAsync(max: 2);

        // Contrairement aux erreurs récentes, les runs sains sont inclus ; borné à max, plus récent d'abord.
        Assert.Equal(2, activite.Count);
        Assert.Equal(RunStatut.Ok, activite[0].Statut);
        Assert.Equal(200, activite[0].VolumeOctets);
        Assert.Equal(RunStatut.Ko, activite[1].Statut);
        Assert.Equal("panne", activite[1].Erreurs);
        Assert.Equal("Dossier Démo", activite[0].DossierNom);
        Assert.Equal("AVEIA", activite[0].ClientNom);
        Assert.Equal(Harnais.Depart - TimeSpan.FromDays(1), activite[0].DebutUtc);
    }
}
