using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pennysaver.Core.Entities;
using Pennysaver.Core.PennyLane;
using Pennysaver.Core.Security;
using Pennysaver.Core.Services;
using Pennysaver.Data;

namespace Pennysaver.Worker;

/// <summary>Passe changelog v2 d'un dossier, pour chacune des 6 ressources accessibles :
/// reprise par curseur mémorisé (sinon start_date = now − 27 j, mur serveur à 28 j),
/// checkpoint après CHAQUE page, events insert/update sur ledger_entry_lines →
/// ResyncPiecesRequis, deletes consignés (tombstone non mappable en V1 pour les lignes),
/// 422 « trop ancien » → reset UNE fois + alerte « trou changelog » consignée.</summary>
public sealed class ChangelogService(
    PennysaverDbContext db,
    ISecretProtector secretProtector,
    IPennyLaneClientFactory clientFactory,
    TimeProvider timeProvider,
    ILogger<ChangelogService> logger) : IChangelogService
{
    private const int MaxPagesParRessource = 500; // garde-fou anti-boucle infinie
    private static readonly TimeSpan FenetreDepart = TimeSpan.FromDays(27); // mur serveur à 28 j

    public async Task<Guid> RunAsync(Guid dossierId, CancellationToken ct = default)
    {
        var dossier = await db.Dossiers
            .Include(d => d.Cabinet)
            .FirstOrDefaultAsync(d => d.Id == dossierId, ct)
            ?? throw new InvalidOperationException($"Dossier {dossierId} introuvable.");

        var report = new RunReport
        {
            DossierId = dossierId,
            Type = RunType.Diff,
            DebutUtc = timeProvider.GetUtcNow(),
            Statut = RunStatut.Running,
        };
        db.RunReports.Add(report);
        await db.SaveChangesAsync(ct);

        var notes = new List<string>();
        try
        {
            var v2 = clientFactory.CreateV2(secretProtector.Unprotect(dossier.Cabinet!.TokenChiffre));

            var ressourcesOk = 0;
            foreach (var ressource in PlChangelogRessources.Toutes)
            {
                try
                {
                    var nbEvents = await TraiterRessourceAsync(v2, dossier, ressource, notes, ct);
                    ressourcesOk++;
                    logger.LogInformation("Changelog « {Ressource} » du dossier « {Dossier} » : {NbEvents} événement(s).",
                        ressource, dossier.Nom, nbEvents);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Seule l'annulation RÉELLEMENT demandée se propage : un timeout HttpClient
                    // (TaskCanceledException, token non annulé) est une erreur partielle consignée.
                    throw;
                }
                catch (Exception ex)
                {
                    notes.Add($"Changelog « {ressource} » en échec : {ex.Message}");
                    logger.LogError(ex, "Changelog « {Ressource} » du dossier {DossierId} en échec : {Message}",
                        ressource, dossierId, ex.Message);
                }
            }

            // Ok même avec des erreurs partielles (champ Erreurs rempli) ; Ko si AUCUNE ressource n'a abouti.
            report.Statut = ressourcesOk > 0 ? RunStatut.Ok : RunStatut.Ko;
            report.FinUtc = timeProvider.GetUtcNow();
            report.Erreurs = notes.Count > 0 ? string.Join("\n", notes) : null;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            var rapport = await db.RunReports.FirstOrDefaultAsync(r => r.Id == report.Id, CancellationToken.None);
            if (rapport is null)
            {
                // Le client (cascade) a été supprimé pendant le run : rien à persister, on sort proprement.
                logger.LogError(ex,
                    "Changelog du dossier {DossierId} : RunReport supprimé pendant le run (dossier/client supprimé), " +
                    "rapport Ko non persistable. Erreur d'origine : {Message}", dossierId, ex.Message);
                return report.Id;
            }
            rapport.Statut = RunStatut.Ko;
            rapport.FinUtc = timeProvider.GetUtcNow();
            notes.Add($"Échec fatal de la passe changelog : {ex.Message}");
            rapport.Erreurs = string.Join("\n", notes);
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogError(ex, "Passe changelog du dossier {DossierId} en échec fatal : {Message}", dossierId, ex.Message);
        }

        return report.Id;
    }

    private async Task<int> TraiterRessourceAsync(
        ICompanyV2Client v2, Dossier dossier, string ressource, List<string> notes, CancellationToken ct)
    {
        var cleCheckpoint = CheckpointRessources.Changelog(ressource);
        var checkpoint = await db.Checkpoints.FindAsync([dossier.Id, cleCheckpoint], ct);

        var cursor = checkpoint?.DernierCursor;
        DateTimeOffset? startDate = cursor is null ? timeProvider.GetUtcNow() - FenetreDepart : null;

        var resetFait = false;
        var nbEvents = 0;
        DateTimeOffset? maxProcessedAt = null;
        var pages = 0;

        while (true)
        {
            if (++pages > MaxPagesParRessource)
            {
                notes.Add($"Changelog « {ressource} » : garde-fou de {MaxPagesParRessource} pages atteint, " +
                          "arrêt de la passe (reprise au prochain run grâce au checkpoint).");
                break;
            }

            PlChangelogPage page;
            try
            {
                page = await v2.GetChangelogPageAsync(dossier.PlCompanyId, ressource, startDate, cursor, ct);
            }
            catch (PennyLaneApiException ex) when (ex.EstTropAncien && !resetFait)
            {
                // Mur des 28 jours : curseur/date trop ancien → reset contrôlé, UNE seule fois.
                resetFait = true;
                notes.Add($"Trou changelog sur « {ressource} » : curseur trop ancien (mur PennyLane des 28 jours). " +
                          "Reprise à J-27 : des événements ont pu être perdus, un re-backfill du dossier est recommandé.");
                cursor = null;
                startDate = timeProvider.GetUtcNow() - FenetreDepart;
                if (checkpoint is not null)
                {
                    checkpoint.DernierCursor = null;
                    checkpoint.UpdatedAtUtc = timeProvider.GetUtcNow();
                    await db.SaveChangesAsync(ct);
                }
                continue;
            }

            foreach (var item in page.Items)
            {
                nbEvents++;
                var operation = item.Operation?.ToLowerInvariant();

                if (ressource == PlChangelogRessources.LedgerEntryLines && operation is "insert" or "update")
                    dossier.ResyncPiecesRequis = true; // le prochain backfill re-balaie les ledger_entries

                if (operation == "delete")
                {
                    notes.Add(ressource == PlChangelogRessources.LedgerEntryLines
                        ? $"Suppression détectée sur « ledger_entry_lines » (id de ligne {item.Id}) : tombstone non posé — " +
                          "l'id changelog est un id de LIGNE, pas d'écriture, jointure non mappable en V1 (décision docs/07b). " +
                          "L'objet sauvegardé est conservé."
                        : $"Suppression détectée sur « {ressource} » (id {item.Id}) : consignée, " +
                          "l'objet sauvegardé est conservé (tombstone non posé en V1).")
                        ;
                }

                if (item.ProcessedAt is { } processedAt && (maxProcessedAt is null || processedAt > maxProcessedAt))
                    maxProcessedAt = processedAt;
            }

            // Checkpoint APRÈS CHAQUE PAGE.
            checkpoint ??= AjouterCheckpoint(dossier.Id, cleCheckpoint);
            if (page.NextCursor is not null)
                checkpoint.DernierCursor = page.NextCursor;
            if (maxProcessedAt is { } max &&
                (checkpoint.DernierProcessedAtUtc is null || max > checkpoint.DernierProcessedAtUtc))
            {
                checkpoint.DernierProcessedAtUtc = max;
            }
            checkpoint.UpdatedAtUtc = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);

            if (!page.HasMore)
                break;
            if (page.NextCursor is null)
            {
                // Anomalie de contrat API (comportement non prouvé par le POC) : repartir sans
                // curseur NI start_date risquerait un reset intempestif ou une boucle. On s'arrête,
                // le checkpoint garde le dernier curseur valide pour le prochain run.
                notes.Add($"Changelog « {ressource} » : anomalie de contrat API (has_more=true sans next_cursor) — " +
                          "arrêt de la ressource, reprise au prochain run depuis le dernier curseur valide.");
                break;
            }
            cursor = page.NextCursor;
            startDate = null;
        }

        return nbEvents;
    }

    private Checkpoint AjouterCheckpoint(Guid dossierId, string ressource)
    {
        var checkpoint = new Checkpoint
        {
            DossierId = dossierId,
            Ressource = ressource,
            UpdatedAtUtc = timeProvider.GetUtcNow(),
        };
        db.Checkpoints.Add(checkpoint);
        return checkpoint;
    }
}
