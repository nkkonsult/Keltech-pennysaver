using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pennysaver.Core.Entities;
using Pennysaver.Core.PennyLane;
using Pennysaver.Core.Security;
using Pennysaver.Core.Services;
using Pennysaver.Core.Storage;
using Pennysaver.Data;

namespace Pennysaver.Worker;

/// <summary>Backfill complet et REPRENABLE d'un dossier (docs/07b §4) : snapshots paramétrage,
/// FEC par exercice (poll 3 s, téléchargement immédiat — URL présignée expirant en 30 min),
/// justificatifs page à page (dédup PlLedgerEntryId, checkpoint après CHAQUE page), manifest CSV.
/// Les secrets déchiffrés ne sortent jamais du scope de la méthode. Aucune exception n'est
/// propagée : un échec fatal produit un RunReport Ko (le runner journalise).</summary>
public sealed class BackfillService(
    PennysaverDbContext db,
    ISecretProtector secretProtector,
    IPennyLaneClientFactory clientFactory,
    IStorageFactory storageFactory,
    TimeProvider timeProvider,
    ILogger<BackfillService> logger) : IBackfillService
{
    private static readonly string[] RessourcesParametrage = ["journals", "ledger_accounts", "bank_accounts"];
    private static readonly TimeSpan IntervallePollFec = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TimeoutPollFec = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FraicheurFecExerciceOuvert = TimeSpan.FromDays(30);

    public async Task<Guid> RunAsync(Guid dossierId, BackfillOptions options, CancellationToken ct = default)
    {
        // a. Charge dossier + cabinet + client + S3Config du client.
        var dossier = await db.Dossiers
            .Include(d => d.Cabinet!).ThenInclude(c => c.Client)
            .FirstOrDefaultAsync(d => d.Id == dossierId, ct)
            ?? throw new InvalidOperationException($"Dossier {dossierId} introuvable.");
        var cabinet = dossier.Cabinet!;
        var client = cabinet.Client!;
        var s3Config = await db.S3Configs.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ClientId == client.Id, ct);

        // b. RunReport Running, persisté immédiatement.
        var report = new RunReport
        {
            DossierId = dossierId,
            Type = RunType.Backfill,
            DebutUtc = timeProvider.GetUtcNow(),
            Statut = RunStatut.Running,
        };
        db.RunReports.Add(report);
        await db.SaveChangesAsync(ct);

        if (s3Config is null)
        {
            report.Statut = RunStatut.Ko;
            report.FinUtc = timeProvider.GetUtcNow();
            report.Erreurs = $"Aucune configuration S3 pour le client « {client.Nom} » : " +
                             $"sauvegarde du dossier « {dossier.Nom} » impossible. " +
                             "Renseignez le stockage S3 du client puis relancez le backfill.";
            await db.SaveChangesAsync(ct);
            logger.LogError("{Erreur}", report.Erreurs);
            return report.Id;
        }

        var erreurs = new List<string>();
        var nbPieces = 0;
        long volumeOctets = 0;

        try
        {
            // c. Déchiffrement des secrets — les clairs ne sortent jamais de ce scope (ni log, ni champ).
            var api = clientFactory.CreateFirmV1(secretProtector.Unprotect(cabinet.TokenChiffre));
            var storage = storageFactory.Create(new S3ConnectionSettings(
                s3Config.Endpoint,
                s3Config.Region,
                s3Config.Bucket,
                secretProtector.Unprotect(s3Config.AccessKeyChiffre),
                secretProtector.Unprotect(s3Config.SecretChiffre),
                s3Config.PathStyle,
                s3Config.RetentionJours));

            // d.
            await storage.EnsureBucketAsync(ct);

            // e.
            var prefix = StorageKeys.DossierPrefix(cabinet.Nom, dossier.Nom, dossier.PlCompanyId);

            // f. Snapshots de paramétrage — un échec (ex. 403 scope) est une erreur PARTIELLE.
            foreach (var ressource in RessourcesParametrage)
            {
                try
                {
                    using var doc = await api.GetRawAsync(dossier.PlCompanyId, ressource, ct);
                    var json = JsonSerializer.SerializeToUtf8Bytes(doc.RootElement);
                    await storage.PutAsync(StorageKeys.Parametrage(prefix, ressource), json, "application/json", ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    erreurs.Add($"Snapshot paramétrage « {ressource} » en échec : {ex.Message}");
                }
            }

            // g. FEC par exercice.
            var exercices = await api.GetFiscalYearsAsync(dossier.PlCompanyId, ct);
            var exercicesATraiter = options.ExerciceAnnee is int annee
                ? exercices.Where(f => f.Start.Year == annee).ToList()
                : [.. exercices];
            foreach (var exercice in exercicesATraiter)
                volumeOctets += await SauvegarderFecAsync(api, storage, dossier, prefix, exercice, erreurs, ct);

            // h. Justificatifs via ledger_entries, page à page, checkpoint après chaque page.
            (nbPieces, var volumePdf) = await SauvegarderJustificatifsAsync(api, storage, dossier, prefix, options, erreurs, ct);
            volumeOctets += volumePdf;

            // i. Manifest CSV (miroir du PieceIndex du dossier).
            await EcrireManifestAsync(storage, dossier.Id, prefix, ct);

            // j. Clôture.
            var maintenant = timeProvider.GetUtcNow();
            dossier.DernierBackfillUtc = maintenant;
            dossier.ResyncPiecesRequis = false;
            dossier.BackfillTermine = await TousExercicesCouvertsAsync(dossier.Id, exercices, ct);
            report.NbPieces = nbPieces;
            report.VolumeOctets = volumeOctets;
            report.FinUtc = maintenant;
            report.Statut = RunStatut.Ok;
            report.Erreurs = erreurs.Count > 0 ? string.Join("\n", erreurs) : null;
            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "Backfill du dossier « {Dossier} » terminé : {NbPieces} pièce(s), {Volume} octet(s), {NbErreurs} erreur(s) partielle(s).",
                dossier.Nom, nbPieces, volumeOctets, erreurs.Count);
        }
        catch (Exception ex)
        {
            // Échec fatal : RunReport Ko, PAS de propagation (le runner journalise déjà chaque job).
            db.ChangeTracker.Clear(); // abandonne tout état intermédiaire non validé
            var rapport = await db.RunReports.FirstAsync(r => r.Id == report.Id, CancellationToken.None);
            rapport.Statut = RunStatut.Ko;
            rapport.FinUtc = timeProvider.GetUtcNow();
            rapport.NbPieces = nbPieces;
            rapport.VolumeOctets = volumeOctets;
            erreurs.Add($"Échec fatal du backfill : {ex.Message}");
            rapport.Erreurs = string.Join("\n", erreurs);
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogError(ex, "Backfill du dossier {DossierId} en échec fatal : {Message}", dossierId, ex.Message);
        }

        return report.Id;
    }

    /// <summary>Export FEC d'un exercice : skip si déjà fait ET (exercice clos OU fait il y a
    /// moins de 30 jours) ; sinon création + poll toutes les 3 s (timeout 5 min) + téléchargement
    /// immédiat + upload + checkpoint. Retourne le volume écrit (0 si skip ou erreur consignée).</summary>
    private async Task<long> SauvegarderFecAsync(
        IFirmV1Client api, IStorage storage, Dossier dossier, string prefix,
        PlFiscalYear exercice, List<string> erreurs, CancellationToken ct)
    {
        var ressource = CheckpointRessources.Fec(exercice.Id);
        var checkpoint = await db.Checkpoints.FindAsync([dossier.Id, ressource], ct);
        if (checkpoint is not null)
        {
            var faitLe = checkpoint.DernierProcessedAtUtc ?? checkpoint.UpdatedAtUtc;
            var estClos = string.Equals(exercice.Status, "closed", StringComparison.OrdinalIgnoreCase);
            if (estClos || timeProvider.GetUtcNow() - faitLe < FraicheurFecExerciceOuvert)
                return 0; // déjà couvert
        }

        var job = await api.CreateFecExportAsync(dossier.PlCompanyId, exercice.Start, exercice.Finish, ct);
        var fileUrl = await AttendreFecPretAsync(api, dossier.PlCompanyId, job, exercice, erreurs, ct);
        if (fileUrl is null)
            return 0; // erreur/timeout consigné, exercice suivant

        // Téléchargement IMMÉDIAT : l'URL présignée expire en 30 minutes.
        byte[] contenu;
        try
        {
            await using var flux = await api.DownloadAsync(fileUrl, ct);
            contenu = await LireToutAsync(flux, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            erreurs.Add($"FEC exercice {exercice.Start.Year} : téléchargement en échec : {ex.Message}");
            return 0;
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(contenu));
        await storage.PutAsync(StorageKeys.Fec(prefix, exercice.Start, exercice.Finish), contenu, "text/plain", ct);
        logger.LogInformation("FEC exercice {Annee} sauvegardé ({Octets} octet(s), sha256 {Sha256}).",
            exercice.Start.Year, contenu.Length, sha256);

        checkpoint ??= AjouterCheckpoint(dossier.Id, ressource);
        var maintenant = timeProvider.GetUtcNow();
        checkpoint.DernierProcessedAtUtc = maintenant;
        checkpoint.UpdatedAtUtc = maintenant;
        await db.SaveChangesAsync(ct);
        return contenu.Length;
    }

    /// <summary>Poll du job d'export FEC : toutes les 3 s via TimeProvider, jusqu'à file_url non nul,
    /// statut d'erreur ou timeout (5 min). Erreur/timeout → consigné, retourne null.</summary>
    private async Task<string?> AttendreFecPretAsync(
        IFirmV1Client api, long companyId, PlFecExportJob job,
        PlFiscalYear exercice, List<string> erreurs, CancellationToken ct)
    {
        var debut = timeProvider.GetUtcNow();
        while (true)
        {
            if (!string.IsNullOrEmpty(job.FileUrl))
                return job.FileUrl;
            if (EstStatutErreur(job.Status))
            {
                erreurs.Add($"Export FEC exercice {exercice.Start.Year} : statut « {job.Status} » renvoyé par PennyLane.");
                return null;
            }
            if (timeProvider.GetUtcNow() - debut >= TimeoutPollFec)
            {
                erreurs.Add($"Export FEC exercice {exercice.Start.Year} : délai d'attente dépassé ({TimeoutPollFec.TotalMinutes:0} min).");
                return null;
            }
            await Task.Delay(IntervallePollFec, timeProvider, ct);
            job = await api.GetFecExportAsync(companyId, job.Id, ct);
        }
    }

    private static bool EstStatutErreur(string? statut) =>
        statut is not null &&
        (statut.Contains("error", StringComparison.OrdinalIgnoreCase) ||
         statut.Contains("fail", StringComparison.OrdinalIgnoreCase));

    /// <summary>Justificatifs page à page. Le checkpoint « ledger_entries » mémorise la dernière
    /// page ENTIÈREMENT traitée (reprise mi-parcours garantie). Resync demandé → repart page 1
    /// (la dédup par PlLedgerEntryId rend la re-passe bon marché). Échec d'UNE pièce → consigné.</summary>
    private async Task<(int NbPieces, long VolumeOctets)> SauvegarderJustificatifsAsync(
        IFirmV1Client api, IStorage storage, Dossier dossier, string prefix,
        BackfillOptions options, List<string> erreurs, CancellationToken ct)
    {
        var checkpoint = await db.Checkpoints.FindAsync([dossier.Id, CheckpointRessources.LedgerEntries], ct);
        var page = 1;
        if (!dossier.ResyncPiecesRequis && checkpoint?.DernierCursor is { } curseur &&
            int.TryParse(curseur, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dernierePageTraitee))
        {
            page = dernierePageTraitee + 1;
        }

        var nbPieces = 0;
        long volume = 0;
        while (true)
        {
            var resultat = await api.GetLedgerEntriesPageAsync(dossier.PlCompanyId, page, options.PerPage, ct);
            foreach (var ecriture in resultat.Items)
            {
                if (string.IsNullOrEmpty(ecriture.Attachment?.Url))
                    continue;

                // Dédup : (DossierId, PlLedgerEntryId) — déjà en base OU déjà ajoutée dans cette passe.
                var dejaSauvegardee =
                    db.PiecesIndex.Local.Any(p => p.DossierId == dossier.Id && p.PlLedgerEntryId == ecriture.Id) ||
                    await db.PiecesIndex.AnyAsync(p => p.DossierId == dossier.Id && p.PlLedgerEntryId == ecriture.Id, ct);
                if (dejaSauvegardee)
                    continue;

                try
                {
                    byte[] contenu;
                    await using (var flux = await api.DownloadAsync(ecriture.Attachment.Url, ct))
                        contenu = await LireToutAsync(flux, ct);

                    var sha256 = Convert.ToHexStringLower(SHA256.HashData(contenu));
                    var pieceRef = ecriture.PieceNumber ?? ecriture.Id.ToString(CultureInfo.InvariantCulture);
                    var cle = StorageKeys.Justificatif(prefix, pieceRef, ecriture.InvoiceNumber, tiers: null); // Tiers inconnu en V1
                    await storage.PutAsync(cle, contenu, "application/pdf", ct);

                    db.PiecesIndex.Add(new PieceIndex
                    {
                        DossierId = dossier.Id,
                        PlLedgerEntryId = ecriture.Id,
                        PieceRef = pieceRef,
                        InvoiceNumber = ecriture.InvoiceNumber,
                        EcritureNum = ecriture.Id.ToString(CultureInfo.InvariantCulture),
                        Date = ecriture.Date,
                        Journal = ecriture.Journal,
                        Tiers = null, // V1 : non disponible via ledger_entries
                        Montant = null, // V1 : non disponible via ledger_entries
                        S3Key = cle,
                        Sha256 = sha256,
                        Filename = ecriture.Attachment.Filename ?? "",
                    });
                    nbPieces++;
                    volume += contenu.Length;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    erreurs.Add($"Pièce de l'écriture {ecriture.Id} (réf. {ecriture.PieceNumber ?? "?"}) : {ex.Message}");
                }
            }

            // Checkpoint APRÈS CHAQUE PAGE : la page est entièrement traitée.
            checkpoint ??= AjouterCheckpoint(dossier.Id, CheckpointRessources.LedgerEntries);
            checkpoint.DernierCursor = page.ToString(CultureInfo.InvariantCulture);
            checkpoint.UpdatedAtUtc = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(ct);

            if (resultat.Items.Count < options.PerPage)
                break;
            if (resultat.TotalPages is { } totalPages && page >= totalPages)
                break;
            page++;
        }

        return (nbPieces, volume);
    }

    /// <summary>Manifest CSV (réécrit à chaque run) : miroir du PieceIndex du dossier.</summary>
    private async Task EcrireManifestAsync(IStorage storage, Guid dossierId, string prefix, CancellationToken ct)
    {
        var pieces = await db.PiecesIndex.AsNoTracking()
            .Where(p => p.DossierId == dossierId)
            .OrderBy(p => p.Date).ThenBy(p => p.PieceRef)
            .ToListAsync(ct);

        var csv = new StringBuilder();
        csv.AppendLine("piece_ref,invoice_number,ecriture_num,date,journal,tiers,montant,fichier,sha256,s3_key");
        foreach (var piece in pieces)
        {
            csv.Append(ChampCsv(piece.PieceRef)).Append(',')
               .Append(ChampCsv(piece.InvoiceNumber)).Append(',')
               .Append(ChampCsv(piece.EcritureNum)).Append(',')
               .Append(piece.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
               .Append(ChampCsv(piece.Journal)).Append(',')
               .Append(ChampCsv(piece.Tiers)).Append(',')
               .Append(piece.Montant?.ToString(CultureInfo.InvariantCulture)).Append(',')
               .Append(ChampCsv(piece.Filename)).Append(',')
               .Append(piece.Sha256).Append(',')
               .Append(ChampCsv(piece.S3Key)).AppendLine();
        }

        await storage.PutAsync(StorageKeys.Manifest(prefix), Encoding.UTF8.GetBytes(csv.ToString()), "text/csv", ct);
    }

    private static string ChampCsv(string? champ)
    {
        if (string.IsNullOrEmpty(champ)) return "";
        return champ.IndexOfAny([',', '"', '\n', '\r']) >= 0
            ? $"\"{champ.Replace("\"", "\"\"")}\""
            : champ;
    }

    /// <summary>« Tout couvert » = chaque exercice connu de PennyLane a un checkpoint FEC
    /// (posé lors d'un export réussi, dans cette passe ou une précédente).</summary>
    private async Task<bool> TousExercicesCouvertsAsync(Guid dossierId, IReadOnlyList<PlFiscalYear> exercices, CancellationToken ct)
    {
        foreach (var exercice in exercices)
        {
            var checkpoint = await db.Checkpoints.FindAsync([dossierId, CheckpointRessources.Fec(exercice.Id)], ct);
            if (checkpoint is null)
                return false;
        }
        return true;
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

    private static async Task<byte[]> LireToutAsync(Stream flux, CancellationToken ct)
    {
        using var tampon = new MemoryStream();
        await flux.CopyToAsync(tampon, ct);
        return tampon.ToArray();
    }
}
