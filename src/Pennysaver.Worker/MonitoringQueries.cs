using Microsoft.EntityFrameworkCore;
using Pennysaver.Core.Entities;
using Pennysaver.Core.Monitoring;
using Pennysaver.Data;

namespace Pennysaver.Worker;

/// <summary>Requêtes de monitoring (EF) : un état par dossier (dernier run, volumétrie, fraîcheur
/// changelog, échecs consécutifs, alerte), et journal des erreurs récentes. Volumétrie V1 :
/// petites tables → agrégats assemblés en mémoire (compatible SQLite ET PostgreSQL).</summary>
public sealed class MonitoringQueries(PennysaverDbContext db, TimeProvider timeProvider) : IMonitoringQueries
{
    private const string PrefixeChangelog = "changelog:";

    public async Task<IReadOnlyList<DossierEtat>> GetEtatsAsync(CancellationToken ct = default)
    {
        var maintenant = timeProvider.GetUtcNow();

        var dossiers = await db.Dossiers.AsNoTracking()
            .Include(d => d.Cabinet).ThenInclude(c => c!.Client)
            .ToListAsync(ct);

        var rapportsParDossier = (await db.RunReports.AsNoTracking().ToListAsync(ct))
            .GroupBy(r => r.DossierId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.DebutUtc).ToList());

        var nbPiecesParDossier = await db.PiecesIndex.AsNoTracking()
            .GroupBy(p => p.DossierId)
            .Select(g => new { DossierId = g.Key, Nb = g.Count() })
            .ToDictionaryAsync(x => x.DossierId, x => x.Nb, ct);

        var dernierChangelogParDossier = (await db.Checkpoints.AsNoTracking()
            .Where(c => c.Ressource.StartsWith(PrefixeChangelog))
            .ToListAsync(ct))
            .GroupBy(c => c.DossierId)
            .ToDictionary(g => g.Key, g => g.Max(c => c.DernierProcessedAtUtc ?? c.UpdatedAtUtc));

        var etats = new List<DossierEtat>(dossiers.Count);
        foreach (var dossier in dossiers
            .OrderBy(d => d.Cabinet!.Client!.Nom)
            .ThenBy(d => d.Cabinet!.Nom)
            .ThenBy(d => d.Nom))
        {
            var rapports = rapportsParDossier.GetValueOrDefault(dossier.Id) ?? [];
            var dernierRun = rapports.FirstOrDefault();

            // Échecs consécutifs en partant du plus récent (un run Running en cours n'interrompt pas la série).
            var echecsConsecutifs = 0;
            foreach (var rapport in rapports)
            {
                if (rapport.Statut == RunStatut.Ko) echecsConsecutifs++;
                else if (rapport.Statut == RunStatut.Ok) break;
            }

            var volumeOctets = rapports.Where(r => r.Statut == RunStatut.Ok).Sum(r => r.VolumeOctets);
            DateTimeOffset? dernierChangelog = dernierChangelogParDossier.TryGetValue(dossier.Id, out var max) ? max : null;
            var backfillJamaisLance = dossier.Actif && !rapports.Any(r => r.Type == RunType.Backfill);

            var (alerte, message) = CalculerAlerte(maintenant, dernierChangelog, echecsConsecutifs, backfillJamaisLance);

            etats.Add(new DossierEtat(
                dossier.Cabinet!.ClientId, dossier.Cabinet.Client!.Nom,
                dossier.CabinetId, dossier.Cabinet.Nom,
                dossier.Id, dossier.Nom, dossier.PlCompanyId,
                dossier.BackfillTermine,
                dernierRun?.DebutUtc, dernierRun?.Statut, dernierRun?.Type,
                nbPiecesParDossier.GetValueOrDefault(dossier.Id), volumeOctets,
                dernierChangelog,
                echecsConsecutifs,
                alerte, message));
        }

        return etats;
    }

    /// <summary>Logique d'alerte pure (seuils : <see cref="SeuilsAlerte"/>) :
    /// Rouge si le dernier événement changelog date de ≥ 28 jours (trou irrécupérable) ;
    /// Orange si &gt; 21 jours, ou ≥ 2 échecs consécutifs, ou backfill jamais lancé sur un dossier actif.</summary>
    public static (AlerteNiveau Niveau, string? Message) CalculerAlerte(
        DateTimeOffset maintenantUtc,
        DateTimeOffset? dernierChangelogUtc,
        int echecsConsecutifs,
        bool backfillJamaisLance)
    {
        if (dernierChangelogUtc is { } dernierRouge)
        {
            var ageJours = (maintenantUtc - dernierRouge).TotalDays;
            if (ageJours >= SeuilsAlerte.TrouChangelogRougeJours)
            {
                return (AlerteNiveau.Rouge,
                    $"Trou changelog irrécupérable : {ageJours:0} jours sans événement, au-delà du mur PennyLane " +
                    $"de {SeuilsAlerte.TrouChangelogRougeJours} jours — re-backfill requis.");
            }
        }

        var messages = new List<string>();
        if (dernierChangelogUtc is { } dernierOrange)
        {
            var ageJours = (maintenantUtc - dernierOrange).TotalDays;
            if (ageJours > SeuilsAlerte.TrouChangelogOrangeJours)
            {
                messages.Add($"Aucun événement changelog depuis {ageJours:0} jours " +
                             $"(le trou devient irrécupérable à {SeuilsAlerte.TrouChangelogRougeJours} jours) : vérifier la passe nocturne.");
            }
        }
        if (echecsConsecutifs >= SeuilsAlerte.EchecsConsecutifsAlerte)
            messages.Add($"{echecsConsecutifs} runs en échec consécutifs : consulter les erreurs récentes.");
        if (backfillJamaisLance)
            messages.Add("Backfill jamais lancé sur ce dossier actif : lancer la sauvegarde initiale.");

        return messages.Count > 0
            ? (AlerteNiveau.Orange, string.Join(" ", messages))
            : (AlerteNiveau.Aucune, null);
    }

    public async Task<IReadOnlyList<ErreurRecente>> GetErreursRecentesAsync(int max = 50, CancellationToken ct = default)
    {
        var rapports = await db.RunReports.AsNoTracking()
            .Where(r => r.Erreurs != null || r.Statut == RunStatut.Ko)
            .Include(r => r.Dossier).ThenInclude(d => d!.Cabinet).ThenInclude(c => c!.Client)
            .ToListAsync(ct);

        return rapports
            .OrderByDescending(r => r.DebutUtc)
            .Take(max)
            .Select(r => new ErreurRecente(
                r.FinUtc ?? r.DebutUtc,
                r.DossierId,
                r.Dossier!.Nom,
                r.Dossier.Cabinet!.Client!.Nom,
                r.Erreurs ?? $"Run {r.Type} en échec sans détail."))
            .ToList();
    }
}
