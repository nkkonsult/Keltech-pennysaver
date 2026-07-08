namespace Pennysaver.Core.Services;

/// <param name="ExerciceAnnee">Si posé, limite l'export FEC aux exercices dont l'année de début
/// correspond (utilisé par le test d'intégration : exercice 2023 seul).</param>
/// <param name="PerPage">Taille de page ledger_entries.</param>
public sealed record BackfillOptions(int? ExerciceAnnee = null, int PerPage = 100)
{
    public static readonly BackfillOptions Defaut = new();
}

/// <summary>Backfill complet et REPRENABLE d'un dossier : snapshots paramétrage, FEC par exercice,
/// justificatifs via ledger_entries (dédup PlLedgerEntryId), manifest. Retourne l'id du RunReport.</summary>
public interface IBackfillService
{
    Task<Guid> RunAsync(Guid dossierId, BackfillOptions options, CancellationToken ct = default);
}

/// <summary>Passe changelog v2 d'un dossier (6 ressources) : reprise par curseur, checkpoint après
/// chaque page, gestion du mur des 28 jours (422 → reset + alerte). Retourne l'id du RunReport.</summary>
public interface IChangelogService
{
    Task<Guid> RunAsync(Guid dossierId, CancellationToken ct = default);
}
