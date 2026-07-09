using Microsoft.EntityFrameworkCore;
using Pennysaver.Core.Entities;
using Pennysaver.Core.Monitoring;
using Pennysaver.Data;

namespace Pennysaver.Worker;

/// <summary>Requêtes de monitoring (EF) : un état par dossier (dernier run, volumétrie, fraîcheur
/// changelog, échecs consécutifs, alerte), et journal des erreurs récentes. Un contexte est créé
/// et disposé PAR MÉTHODE (IDbContextFactory) : le rafraîchissement périodique du dashboard Blazor
/// ne partage jamais un DbContext scoped avec le chargement initial. Les RunReports sont bornés
/// côté SQL (fenêtre 90 jours pour les états, Take(max) pour les erreurs) — jamais chargés en
/// intégralité. NB : DateTimeOffset toujours UTC ici → l'ordre SQL (SQLite TEXT, Npgsql) est correct.</summary>
public sealed class MonitoringQueries(
    IDbContextFactory<PennysaverDbContext> dbFactory,
    TimeProvider timeProvider) : IMonitoringQueries
{
    private const string PrefixeChangelog = "changelog:";
    /// <summary>Fenêtre glissante des RunReports considérés pour l'état d'un dossier
    /// (dernier run, échecs consécutifs, volume).</summary>
    private static readonly TimeSpan FenetreRuns = TimeSpan.FromDays(90);

    public async Task<IReadOnlyList<DossierEtat>> GetEtatsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var maintenant = timeProvider.GetUtcNow();
        var seuilRuns = maintenant - FenetreRuns;

        var dossiers = await db.Dossiers.AsNoTracking()
            .Include(d => d.Cabinet).ThenInclude(c => c!.Client)
            .ToListAsync(ct);

        // Fenêtre 90 jours FILTRÉE EN SQL : jamais de chargement intégral de la table.
        // FromSql (paramétré) car le provider SQLite refuse la traduction LINQ des comparaisons
        // DateTimeOffset ; les valeurs sont TOUJOURS UTC (+00:00) → le filtre SQL (TEXT ISO 8601
        // sous SQLite, timestamptz sous Npgsql) est correct dans les deux cas.
        var rapportsParDossier = (await db.RunReports
            .FromSql($"""SELECT * FROM "RunReports" WHERE "DebutUtc" >= {seuilRuns}""")
            .AsNoTracking()
            .ToListAsync(ct))
            .GroupBy(r => r.DossierId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.DebutUtc).ToList());

        // « Backfill jamais lancé » se juge sur TOUT l'historique (agrégat SQL léger),
        // pas sur la fenêtre : un backfill d'il y a 100 jours compte toujours.
        var dossiersAvecBackfill = (await db.RunReports.AsNoTracking()
            .Where(r => r.Type == RunType.Backfill)
            .Select(r => r.DossierId)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet();

        var nbPiecesParDossier = await db.PiecesIndex.AsNoTracking()
            .GroupBy(p => p.DossierId)
            .Select(g => new { DossierId = g.Key, Nb = g.Count() })
            .ToDictionaryAsync(x => x.DossierId, x => x.Nb, ct);

        // Fraîcheur changelog = MIN sur les 6 ressources : le dossier est aussi frais que sa
        // ressource LA PLUS en retard. Une ressource sans event (DernierProcessedAtUtc null)
        // contribue ≈ maintenant via UpdatedAtUtc (bumpé à chaque passe) et ne masque donc
        // jamais un curseur périmé sur une autre ressource.
        var dernierChangelogParDossier = (await db.Checkpoints.AsNoTracking()
            .Where(c => c.Ressource.StartsWith(PrefixeChangelog))
            .ToListAsync(ct))
            .GroupBy(c => c.DossierId)
            .ToDictionary(g => g.Key, g => g.Min(c => c.DernierProcessedAtUtc ?? c.UpdatedAtUtc));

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
            DateTimeOffset? dernierChangelog = dernierChangelogParDossier.TryGetValue(dossier.Id, out var min) ? min : null;
            var backfillJamaisLance = dossier.Actif && !dossiersAvecBackfill.Contains(dossier.Id);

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
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Tri + LIMIT EXÉCUTÉS EN SQL avant matérialisation : seuls « max » rapports sont chargés,
        // quel que soit l'historique. FromSql (paramétré) car le provider SQLite refuse la
        // traduction LINQ de l'ORDER BY DateTimeOffset ; valeurs toujours UTC → ordre SQL correct
        // (TEXT ISO 8601 sous SQLite, timestamptz sous Npgsql). LIMIT existe dans les deux dialectes.
        var rapports = await db.RunReports
            .FromSql($"""
                SELECT * FROM "RunReports"
                WHERE "Erreurs" IS NOT NULL OR "Statut" = 'Ko'
                ORDER BY "DebutUtc" DESC
                LIMIT {max}
                """)
            .AsNoTracking()
            .Include(r => r.Dossier).ThenInclude(d => d!.Cabinet).ThenInclude(c => c!.Client)
            .ToListAsync(ct);

        return rapports
            .OrderByDescending(r => r.DebutUtc) // l'ordre du sous-select n'est pas garanti après composition
            .Select(r => new ErreurRecente(
                r.FinUtc ?? r.DebutUtc,
                r.DossierId,
                r.Dossier!.Nom,
                r.Dossier.Cabinet!.Client!.Nom,
                r.Erreurs ?? $"Run {r.Type} en échec sans détail."))
            .ToList();
    }

    public async Task<IReadOnlyList<ActiviteRecente>> GetActiviteRecenteAsync(int max = 50, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Même contrat que GetErreursRecentesAsync (tri + LIMIT en SQL, FromSql paramétré),
        // mais TOUS les runs : le fil d'activité montre aussi ce qui s'est bien passé.
        var rapports = await db.RunReports
            .FromSql($"""
                SELECT * FROM "RunReports"
                ORDER BY "DebutUtc" DESC
                LIMIT {max}
                """)
            .AsNoTracking()
            .Include(r => r.Dossier).ThenInclude(d => d!.Cabinet).ThenInclude(c => c!.Client)
            .ToListAsync(ct);

        return rapports
            .OrderByDescending(r => r.DebutUtc) // l'ordre du sous-select n'est pas garanti après composition
            .Select(r => new ActiviteRecente(
                r.DossierId,
                r.Dossier!.Nom,
                r.Dossier.Cabinet!.Nom,
                r.Dossier.Cabinet.Client!.Nom,
                r.Type, r.Statut,
                r.DebutUtc, r.FinUtc,
                r.NbPieces, r.VolumeOctets, r.Erreurs))
            .ToList();
    }
}
