using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pennysaver.Core.Entities;
using Pennysaver.Core.PennyLane;
using Pennysaver.Core.Security;
using Pennysaver.Core.Services;
using Pennysaver.Core.Storage;
using Pennysaver.Data;

namespace Pennysaver.Worker;

/// <summary>Backfill complet et REPRENABLE d'un dossier (docs/07b §4) : snapshots paramétrage,
/// FEC par exercice (poll 3 s, téléchargement immédiat — URL présignée expirant en 30 min),
/// grand livre analytique par exercice (xlsx, si Client.SauvegarderGrandLivre), justificatifs
/// page à page (dédup PlLedgerEntryId, checkpoint après CHAQUE page), GED par curseur
/// (si Client.SauvegarderGed, dédup PlFileId + updated_at), manifests CSV.
/// Les secrets déchiffrés ne sortent jamais du scope de la méthode. Aucune exception n'est
/// propagée : un échec fatal produit un RunReport Ko (le runner journalise).</summary>
public sealed class BackfillService(
    PennysaverDbContext db,
    ISecretProtector secretProtector,
    IPennyLaneClientFactory clientFactory,
    IStorageFactory storageFactory,
    TimeProvider timeProvider,
    IOptions<WorkerOptions> workerOptions,
    ILogger<BackfillService> logger) : IBackfillService
{
    private static readonly string[] RessourcesParametrage = ["journals", "ledger_accounts", "bank_accounts"];
    private static readonly TimeSpan IntervallePollExport = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TimeoutPollExport = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FraicheurExportExerciceOuvert = TimeSpan.FromDays(30);
    /// <summary>Les URLs présignées d'une page de ledger_entries expirent en 30 min : au-delà de
    /// 20 min de traitement de la page, on la re-demande pour rafraîchir les URLs avant téléchargement.</summary>
    private static readonly TimeSpan FraicheurUrlsPage = TimeSpan.FromMinutes(20);
    private const string StatutExerciceClos = "closed";
    private const string ContentTypeXlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    /// <summary>Taille de page du balayage GED (dms/files, limit prouvé docs/03 §9).</summary>
    private const int TailleLotGed = 100;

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
            // Filtre : un TaskCanceledException de timeout HttpClient N'EST PAS une annulation
            // demandée — seule l'annulation réelle du token se propage.
            foreach (var ressource in RessourcesParametrage)
            {
                try
                {
                    using var doc = await api.GetRawAsync(dossier.PlCompanyId, ressource, ct);
                    var json = JsonSerializer.SerializeToUtf8Bytes(doc.RootElement);
                    await storage.PutAsync(StorageKeys.Parametrage(prefix, ressource), json, "application/json", ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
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

            // g2. Grand livre analytique par exercice (mêmes exercices, même filtre), si le client
            // l'a activé. Flag à false → AUCUN appel AGL. Échec/timeout d'UN exercice = erreur
            // PARTIELLE (l'enveloppe couvre aussi la création du job), l'exercice suivant continue.
            if (client.SauvegarderGrandLivre)
            {
                foreach (var exercice in exercicesATraiter)
                {
                    try
                    {
                        volumeOctets += await SauvegarderGrandLivreAsync(api, storage, dossier, prefix, exercice, erreurs, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        erreurs.Add($"Grand livre analytique exercice {exercice.Start.Year} : {ex.Message}");
                    }
                }
            }

            // h. Justificatifs via ledger_entries, page à page, checkpoint après chaque page.
            (nbPieces, var volumePdf, var nbEchecsPieces) =
                await SauvegarderJustificatifsAsync(api, storage, dossier, prefix, options, erreurs, ct);
            volumeOctets += volumePdf;

            // h2. GED (fichiers DMS) si activée sur le client : balayage curseur, checkpoint après
            // chaque page, dédup (DossierId, PlFileId) + updated_at. Flag à false → AUCUN appel dms.
            // Les échecs GED n'affectent PAS ResyncPiecesRequis (mécanisme réservé aux pièces) :
            // l'absence de ligne GedIndex fait retenter naturellement le balayage suivant.
            if (client.SauvegarderGed)
            {
                var (nbGed, volumeGed) = await SauvegarderGedAsync(api, storage, dossier, prefix, erreurs, ct);
                nbPieces += nbGed; // fichiers GED comptés dans NbPieces/VolumeOctets du RunReport
                volumeOctets += volumeGed;
                await EcrireManifestGedAsync(storage, dossier.Id, prefix, ct);
            }

            // i. Manifest CSV (miroir du PieceIndex du dossier).
            await EcrireManifestAsync(storage, dossier.Id, prefix, ct);

            // j. Clôture. ResyncPiecesRequis ne retombe à false que si ZÉRO pièce en échec :
            // sinon le scheduler ré-enfilera un backfill (la dédup rend la re-passe bon marché).
            var maintenant = timeProvider.GetUtcNow();
            dossier.DernierBackfillUtc = maintenant;
            dossier.ResyncPiecesRequis = nbEchecsPieces > 0;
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
            var rapport = await db.RunReports.FirstOrDefaultAsync(r => r.Id == report.Id, CancellationToken.None);
            if (rapport is null)
            {
                // Le client (cascade) a été supprimé pendant le run : rien à persister, on sort proprement.
                logger.LogError(ex,
                    "Backfill du dossier {DossierId} : RunReport supprimé pendant le run (dossier/client supprimé), " +
                    "rapport Ko non persistable. Erreur d'origine : {Message}", dossierId, ex.Message);
                return report.Id;
            }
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

    /// <summary>Export FEC d'un exercice. Le checkpoint fec:{fyId} mémorise dans DernierCursor
    /// « {statut à l'export}|{sha256} ». Skip : exercice CLOS déjà exporté clos → définitif ;
    /// exercice clos exporté quand il était encore ouvert (ou checkpoint legacy sans statut) →
    /// RÉ-EXPORT une dernière fois (écritures de clôture) ; exercice ouvert → skip si fait il y a
    /// moins de 30 jours. Retourne le volume écrit (0 si skip ou erreur consignée).</summary>
    private async Task<long> SauvegarderFecAsync(
        IFirmV1Client api, IStorage storage, Dossier dossier, string prefix,
        PlFiscalYear exercice, List<string> erreurs, CancellationToken ct)
    {
        var ressource = CheckpointRessources.Fec(exercice.Id);
        var checkpoint = await db.Checkpoints.FindAsync([dossier.Id, ressource], ct);
        var estClos = string.Equals(exercice.Status, StatutExerciceClos, StringComparison.OrdinalIgnoreCase);
        if (checkpoint is not null)
        {
            if (estClos)
            {
                // Clos ET déjà exporté clos → figé pour de bon. Sinon (exporté « open » puis
                // clôturé, ou checkpoint legacy) → ré-export une dernière fois.
                if (string.Equals(ExtraireStatutMemorise(checkpoint.DernierCursor), StatutExerciceClos,
                        StringComparison.OrdinalIgnoreCase))
                    return 0;
            }
            else
            {
                var faitLe = checkpoint.DernierProcessedAtUtc ?? checkpoint.UpdatedAtUtc;
                if (timeProvider.GetUtcNow() - faitLe < FraicheurExportExerciceOuvert)
                    return 0; // exercice ouvert, export assez frais
            }
        }

        var job = await api.CreateFecExportAsync(dossier.PlCompanyId, exercice.Start, exercice.Finish, ct);
        var fileUrl = await AttendreExportPretAsync(job, id => api.GetFecExportAsync(dossier.PlCompanyId, id, ct),
            $"Export FEC exercice {exercice.Start.Year}", erreurs, ct);
        if (fileUrl is null)
            return 0; // erreur/timeout consigné, exercice suivant

        // Téléchargement IMMÉDIAT : l'URL présignée expire en 30 minutes.
        MemoryStream tampon;
        try
        {
            await using var flux = await api.DownloadAsync(fileUrl, ct);
            tampon = await LireToutAsync(flux, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            erreurs.Add($"FEC exercice {exercice.Start.Year} : téléchargement en échec : {ex.Message}");
            return 0;
        }

        using (tampon)
        {
            if (tampon.Length == 0)
            {
                // Contenu vide : NE PAS écrire ni poser de checkpoint (sinon l'exercice serait
                // considéré couvert et le trou deviendrait irréparable).
                erreurs.Add($"FEC exercice {exercice.Start.Year} : contenu vide (0 octet), fichier non sauvegardé.");
                return 0;
            }

            var contenu = tampon.GetBuffer().AsMemory(0, (int)tampon.Length);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(contenu.Span));
            await storage.PutAsync(StorageKeys.Fec(prefix, exercice.Start, exercice.Finish), contenu, "text/plain", ct);
            logger.LogInformation("FEC exercice {Annee} sauvegardé ({Octets} octet(s), sha256 {Sha256}).",
                exercice.Start.Year, tampon.Length, sha256);

            checkpoint ??= AjouterCheckpoint(dossier.Id, ressource);
            var maintenant = timeProvider.GetUtcNow();
            checkpoint.DernierCursor = $"{(exercice.Status ?? "inconnu").ToLowerInvariant()}|{sha256}";
            checkpoint.DernierProcessedAtUtc = maintenant;
            checkpoint.UpdatedAtUtc = maintenant;
            await db.SaveChangesAsync(ct);
            return tampon.Length;
        }
    }

    /// <summary>Checkpoint FEC : DernierCursor = « {statut à l'export}|{sha256} ». Formats legacy
    /// (null ou sans « | ») → statut inconnu (null) : un exercice clos sera ré-exporté une dernière fois.</summary>
    private static string? ExtraireStatutMemorise(string? dernierCursor)
    {
        if (dernierCursor is null)
            return null;
        var separateur = dernierCursor.IndexOf('|');
        return separateur < 0 ? null : dernierCursor[..separateur];
    }

    /// <summary>Export du grand livre analytique d'un exercice (xlsx natif PennyLane, docs/03 §9).
    /// Même cycle de vie que le FEC : checkpoint agl:{fyId} avec DernierCursor = « {statut}|{sha256} »,
    /// skip définitif si clos exporté clos, ré-export unique à la transition open→closed, refresh
    /// 30 jours si ouvert. Échec/timeout = erreur partielle consignée (retourne 0), l'appelant
    /// enveloppe aussi la méthode. Retourne le volume écrit.</summary>
    private async Task<long> SauvegarderGrandLivreAsync(
        IFirmV1Client api, IStorage storage, Dossier dossier, string prefix,
        PlFiscalYear exercice, List<string> erreurs, CancellationToken ct)
    {
        var ressource = CheckpointRessources.Agl(exercice.Id);
        var checkpoint = await db.Checkpoints.FindAsync([dossier.Id, ressource], ct);
        var estClos = string.Equals(exercice.Status, StatutExerciceClos, StringComparison.OrdinalIgnoreCase);
        if (checkpoint is not null)
        {
            if (estClos)
            {
                // Clos ET déjà exporté clos → figé pour de bon (mêmes règles que le FEC).
                if (string.Equals(ExtraireStatutMemorise(checkpoint.DernierCursor), StatutExerciceClos,
                        StringComparison.OrdinalIgnoreCase))
                    return 0;
            }
            else
            {
                var faitLe = checkpoint.DernierProcessedAtUtc ?? checkpoint.UpdatedAtUtc;
                if (timeProvider.GetUtcNow() - faitLe < FraicheurExportExerciceOuvert)
                    return 0; // exercice ouvert, export assez frais
            }
        }

        var job = await api.CreateAglExportAsync(dossier.PlCompanyId, exercice.Start, exercice.Finish, ct);
        var fileUrl = await AttendreExportPretAsync(job, id => api.GetAglExportAsync(dossier.PlCompanyId, id, ct),
            $"Export grand livre analytique exercice {exercice.Start.Year}", erreurs, ct);
        if (fileUrl is null)
            return 0; // erreur/timeout consigné, exercice suivant

        // Téléchargement IMMÉDIAT : l'URL présignée expire en 30 minutes.
        MemoryStream tampon;
        try
        {
            await using var flux = await api.DownloadAsync(fileUrl, ct);
            tampon = await LireToutAsync(flux, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            erreurs.Add($"Grand livre analytique exercice {exercice.Start.Year} : téléchargement en échec : {ex.Message}");
            return 0;
        }

        using (tampon)
        {
            if (tampon.Length == 0)
            {
                // Contenu vide : NE PAS écrire ni poser de checkpoint (sinon l'exercice serait
                // considéré couvert et le trou deviendrait irréparable).
                erreurs.Add($"Grand livre analytique exercice {exercice.Start.Year} : contenu vide (0 octet), fichier non sauvegardé.");
                return 0;
            }

            var contenu = tampon.GetBuffer().AsMemory(0, (int)tampon.Length);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(contenu.Span));
            await storage.PutAsync(StorageKeys.GrandLivre(prefix, exercice.Start, exercice.Finish), contenu, ContentTypeXlsx, ct);
            logger.LogInformation("Grand livre analytique exercice {Annee} sauvegardé ({Octets} octet(s), sha256 {Sha256}).",
                exercice.Start.Year, tampon.Length, sha256);

            checkpoint ??= AjouterCheckpoint(dossier.Id, ressource);
            var maintenant = timeProvider.GetUtcNow();
            checkpoint.DernierCursor = $"{(exercice.Status ?? "inconnu").ToLowerInvariant()}|{sha256}";
            checkpoint.DernierProcessedAtUtc = maintenant;
            checkpoint.UpdatedAtUtc = maintenant;
            await db.SaveChangesAsync(ct);
            return tampon.Length;
        }
    }

    /// <summary>Poll d'un job d'export asynchrone (FEC ou grand livre analytique, même modèle) :
    /// toutes les 3 s via TimeProvider, jusqu'à file_url non nul, statut d'erreur ou timeout (5 min).
    /// Erreur/timeout → consigné (préfixé du libellé), retourne null.</summary>
    private async Task<string?> AttendreExportPretAsync(
        PlFecExportJob job, Func<long, Task<PlFecExportJob>> refetch,
        string libelle, List<string> erreurs, CancellationToken ct)
    {
        var debut = timeProvider.GetUtcNow();
        while (true)
        {
            if (!string.IsNullOrEmpty(job.FileUrl))
                return job.FileUrl;
            if (EstStatutErreur(job.Status))
            {
                erreurs.Add($"{libelle} : statut « {job.Status} » renvoyé par PennyLane.");
                return null;
            }
            if (timeProvider.GetUtcNow() - debut >= TimeoutPollExport)
            {
                erreurs.Add($"{libelle} : délai d'attente dépassé ({TimeoutPollExport.TotalMinutes:0} min).");
                return null;
            }
            await Task.Delay(IntervallePollExport, timeProvider, ct);
            job = await refetch(job.Id);
        }
    }

    private static bool EstStatutErreur(string? statut) =>
        statut is not null &&
        (statut.Contains("error", StringComparison.OrdinalIgnoreCase) ||
         statut.Contains("fail", StringComparison.OrdinalIgnoreCase));

    /// <summary>Justificatifs page à page. Le checkpoint « ledger_entries » mémorise la dernière
    /// page ENTIÈREMENT traitée (reprise mi-parcours garantie). Resync demandé → repart page 1 et
    /// RE-TÉLÉCHARGE les pièces déjà indexées pour détecter les REMPLACEMENTS (sha différent →
    /// nouvel upload + index mis à jour) ; hors resync, dédup stricte (aucun re-téléchargement).
    /// Échec d'UNE pièce → consigné ET compté (le run continue).</summary>
    private async Task<(int NbPieces, long VolumeOctets, int NbEchecs)> SauvegarderJustificatifsAsync(
        IFirmV1Client api, IStorage storage, Dossier dossier, string prefix,
        BackfillOptions options, List<string> erreurs, CancellationToken ct)
    {
        // L'état à l'ENTRÉE du run décide du mode : la clôture réécrira le flag selon les échecs.
        var resyncActif = dossier.ResyncPiecesRequis;
        var checkpoint = await db.Checkpoints.FindAsync([dossier.Id, CheckpointRessources.LedgerEntries], ct);
        var page = 1;
        if (!resyncActif && checkpoint?.DernierCursor is { } curseur &&
            int.TryParse(curseur, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dernierePageTraitee))
        {
            page = dernierePageTraitee + 1;
        }

        var nbPieces = 0;
        long volume = 0;
        var nbEchecs = 0;
        while (true)
        {
            var resultat = await api.GetLedgerEntriesPageAsync(dossier.PlCompanyId, page, options.PerPage, ct);
            var itemsFrais = resultat.Items; // dernière version « fraîche » de la page (URLs valables)
            var pageFetcheeUtc = timeProvider.GetUtcNow();

            foreach (var ecriture in resultat.Items)
            {
                if (string.IsNullOrEmpty(ecriture.Attachment?.Url))
                    continue;

                // Dédup : (DossierId, PlLedgerEntryId) — déjà en base OU déjà ajoutée dans cette passe.
                var existante =
                    db.PiecesIndex.Local.FirstOrDefault(p => p.DossierId == dossier.Id && p.PlLedgerEntryId == ecriture.Id)
                    ?? await db.PiecesIndex.FirstOrDefaultAsync(
                        p => p.DossierId == dossier.Id && p.PlLedgerEntryId == ecriture.Id, ct);
                if (existante is not null && !resyncActif)
                    continue; // hors resync : jamais re-téléchargée
                // En resync, une pièce indexée est RE-téléchargée : un event « update » a pu la remplacer.

                try
                {
                    // URLs présignées périmables (30 min) : page traitée depuis plus de 20 min →
                    // re-fetch de la MÊME page pour rafraîchir les URLs.
                    if (timeProvider.GetUtcNow() - pageFetcheeUtc > FraicheurUrlsPage)
                    {
                        itemsFrais = (await api.GetLedgerEntriesPageAsync(dossier.PlCompanyId, page, options.PerPage, ct)).Items;
                        pageFetcheeUtc = timeProvider.GetUtcNow();
                    }
                    var source = ReferenceEquals(itemsFrais, resultat.Items)
                        ? ecriture
                        : itemsFrais.FirstOrDefault(e => e.Id == ecriture.Id);
                    if (string.IsNullOrEmpty(source?.Attachment?.Url))
                    {
                        nbEchecs++;
                        erreurs.Add($"Pièce de l'écriture {ecriture.Id} (réf. {ecriture.PieceNumber ?? "?"}) : " +
                                    $"introuvable au rafraîchissement de la page {page} (URLs présignées expirées).");
                        continue;
                    }

                    MemoryStream tampon;
                    await using (var flux = await api.DownloadAsync(source.Attachment.Url, ct))
                        tampon = await LireToutAsync(flux, ct);

                    using (tampon)
                    {
                        if (tampon.Length == 0)
                        {
                            // Vide : ni S3 ni index (sinon la dédup rendrait la pièce irréparable).
                            nbEchecs++;
                            erreurs.Add($"Pièce de l'écriture {ecriture.Id} (réf. {ecriture.PieceNumber ?? "?"}) : " +
                                        "contenu vide (0 octet), pièce non sauvegardée.");
                            continue;
                        }

                        var contenu = tampon.GetBuffer().AsMemory(0, (int)tampon.Length);
                        var sha256 = Convert.ToHexStringLower(SHA256.HashData(contenu.Span));
                        if (existante is not null && existante.Sha256 == sha256)
                            continue; // resync : pièce inchangée, rien à faire

                        var pieceRef = source.PieceNumber ?? source.Id.ToString(CultureInfo.InvariantCulture);
                        var cle = StorageKeys.Justificatif(prefix, pieceRef, source.InvoiceNumber, source.Id, source.Attachment.Filename);
                        await storage.PutAsync(cle, contenu, StorageKeys.JustificatifContentType(source.Attachment.Filename), ct);

                        if (existante is null)
                        {
                            db.PiecesIndex.Add(new PieceIndex
                            {
                                DossierId = dossier.Id,
                                PlLedgerEntryId = source.Id,
                                PieceRef = pieceRef,
                                InvoiceNumber = source.InvoiceNumber,
                                EcritureNum = source.Id.ToString(CultureInfo.InvariantCulture),
                                Date = source.Date,
                                Journal = source.Journal,
                                Tiers = null, // V1 : non disponible via ledger_entries
                                Montant = null, // V1 : non disponible via ledger_entries
                                S3Key = cle,
                                Sha256 = sha256,
                                Filename = source.Attachment.Filename ?? "",
                            });
                        }
                        else
                        {
                            // Pièce REMPLACÉE côté PennyLane : l'index suit la nouvelle version
                            // (la clé peut différer de l'ancienne ; l'ancien objet S3 est conservé).
                            existante.PieceRef = pieceRef;
                            existante.InvoiceNumber = source.InvoiceNumber;
                            existante.EcritureNum = source.Id.ToString(CultureInfo.InvariantCulture);
                            existante.Date = source.Date;
                            existante.Journal = source.Journal;
                            existante.S3Key = cle;
                            existante.Sha256 = sha256;
                            existante.Filename = source.Attachment.Filename ?? "";
                        }
                        nbPieces++;
                        volume += tampon.Length;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // Timeout HttpClient inclus (TaskCanceledException sans annulation du token) :
                    // erreur PARTIELLE, comptée pour maintenir ResyncPiecesRequis (retentative nocturne).
                    nbEchecs++;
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

        return (nbPieces, volume, nbEchecs);
    }

    /// <summary>Balayage GED (dms/files) par curseur. Le checkpoint « ged » mémorise dans
    /// DernierCursor le curseur de reprise (next_cursor de la dernière page TRAITÉE) — null quand
    /// le balayage est COMPLET (DernierProcessedAtUtc = date du dernier balayage complet).
    /// Checkpoint + SaveChanges après CHAQUE page : reprise mi-balayage garantie.
    /// Échec d'UN fichier = erreur partielle consignée, le balayage continue (sans effet sur
    /// ResyncPiecesRequis : l'absence de ligne GedIndex fait retenter le balayage suivant).</summary>
    private async Task<(int NbFichiers, long VolumeOctets)> SauvegarderGedAsync(
        IFirmV1Client api, IStorage storage, Dossier dossier, string prefix,
        List<string> erreurs, CancellationToken ct)
    {
        var checkpoint = await db.Checkpoints.FindAsync([dossier.Id, CheckpointRessources.Ged], ct);
        var cursor = checkpoint?.DernierCursor; // non nul = reprise d'un balayage interrompu

        var nbFichiers = 0;
        long volume = 0;
        while (true)
        {
            var page = await api.GetDmsFilesPageAsync(dossier.PlCompanyId, cursor, TailleLotGed, ct);

            foreach (var fichier in page.Items)
            {
                try
                {
                    var (ecrit, octets) = await SauvegarderFichierGedAsync(api, storage, dossier, prefix, fichier, erreurs, ct);
                    nbFichiers += ecrit;
                    volume += octets;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // Timeout HttpClient inclus (TaskCanceledException sans annulation du token).
                    erreurs.Add($"Fichier GED {fichier.Id} (« {fichier.Name ?? "?"} ») : {ex.Message}");
                }
            }

            var balayageComplet = !page.HasMore || page.NextCursor is null;
            if (page.HasMore && page.NextCursor is null)
            {
                // Anomalie de contrat API (comportement non prouvé par le POC) : on s'arrête sans
                // marquer le balayage complet — le prochain run repartira du début (dédup bon marché).
                erreurs.Add("GED : anomalie de contrat API (has_more=true sans next_cursor) — " +
                            "balayage interrompu, reprise complète au prochain run.");
            }

            // Checkpoint APRÈS CHAQUE PAGE : la page est entièrement traitée.
            checkpoint ??= AjouterCheckpoint(dossier.Id, CheckpointRessources.Ged);
            var maintenant = timeProvider.GetUtcNow();
            checkpoint.DernierCursor = balayageComplet ? null : page.NextCursor;
            if (!page.HasMore)
                checkpoint.DernierProcessedAtUtc = maintenant; // fin de balayage complet
            checkpoint.UpdatedAtUtc = maintenant;
            await db.SaveChangesAsync(ct);

            if (balayageComplet)
                break;
            cursor = page.NextCursor;
        }

        return (nbFichiers, volume);
    }

    /// <summary>Un fichier GED : ligne GedIndex absente → téléchargement immédiat (URL présignée
    /// périmable), sha256, upload, INSERT ; présente et updated_at inchangé → skip SANS
    /// téléchargement ; updated_at changé → re-téléchargement puis comparaison sha256 : identique →
    /// simple réalignement de PlUpdatedAtUtc, différent (fichier REMPLACÉ) → nouvel upload sous la
    /// clé recalculée + ligne mise à jour (l'ancien objet S3 est conservé, WORM).
    /// Retourne (1, octets) si un objet a été écrit, (0, 0) sinon.</summary>
    private async Task<(int Ecrit, long Octets)> SauvegarderFichierGedAsync(
        IFirmV1Client api, IStorage storage, Dossier dossier, string prefix,
        PlDmsFile fichier, List<string> erreurs, CancellationToken ct)
    {
        // Dédup : (DossierId, PlFileId) — déjà en base OU déjà ajoutée dans cette passe.
        var existante =
            db.GedIndexes.Local.FirstOrDefault(g => g.DossierId == dossier.Id && g.PlFileId == fichier.Id)
            ?? await db.GedIndexes.FirstOrDefaultAsync(
                g => g.DossierId == dossier.Id && g.PlFileId == fichier.Id, ct);
        if (existante is not null && fichier.UpdatedAt == existante.PlUpdatedAtUtc)
            return (0, 0); // inchangé : AUCUN téléchargement

        if (string.IsNullOrEmpty(fichier.Url))
        {
            erreurs.Add($"Fichier GED {fichier.Id} (« {fichier.Name ?? "?"} ») : aucune URL de téléchargement fournie.");
            return (0, 0);
        }

        MemoryStream tampon;
        await using (var flux = await api.DownloadAsync(fichier.Url, ct))
            tampon = await LireToutAsync(flux, ct);

        using (tampon)
        {
            if (tampon.Length == 0)
            {
                // Vide : ni S3 ni index (l'absence de ligne fera retenter le prochain balayage).
                erreurs.Add($"Fichier GED {fichier.Id} (« {fichier.Name ?? "?"} ») : contenu vide (0 octet), fichier non sauvegardé.");
                return (0, 0);
            }

            var contenu = tampon.GetBuffer().AsMemory(0, (int)tampon.Length);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(contenu.Span));
            if (existante is not null && existante.Sha256 == sha256)
            {
                // updated_at changé mais contenu identique : pas de re-upload, on réaligne
                // seulement le repère de changement (persisté au checkpoint de page).
                existante.PlUpdatedAtUtc = fichier.UpdatedAt;
                return (0, 0);
            }

            var cle = StorageKeys.Ged(prefix, fichier.Path, fichier.Name, fichier.Id, fichier.Url);
            await storage.PutAsync(cle, contenu, GedContentType(cle), ct);

            if (existante is null)
            {
                db.GedIndexes.Add(new GedIndex
                {
                    DossierId = dossier.Id,
                    PlFileId = fichier.Id,
                    Nom = fichier.Name ?? "",
                    Chemin = fichier.Path ?? "",
                    S3Key = cle,
                    Sha256 = sha256,
                    TailleOctets = tampon.Length,
                    PlUpdatedAtUtc = fichier.UpdatedAt,
                    SauvegardeLeUtc = timeProvider.GetUtcNow(),
                });
            }
            else
            {
                // Fichier REMPLACÉ côté PennyLane : l'index suit la nouvelle version (la clé peut
                // différer si le nom/chemin a changé ; l'ancien objet S3 est conservé, WORM).
                existante.Nom = fichier.Name ?? "";
                existante.Chemin = fichier.Path ?? "";
                existante.S3Key = cle;
                existante.Sha256 = sha256;
                existante.TailleOctets = tampon.Length;
                existante.PlUpdatedAtUtc = fichier.UpdatedAt;
                existante.SauvegardeLeUtc = timeProvider.GetUtcNow();
            }
            return (1, tampon.Length);
        }
    }

    /// <summary>Content-Type d'un fichier GED, déduit de l'extension de la CLÉ S3 (héritée du nom
    /// d'origine ou de l'URL, cf. StorageKeys.Ged).</summary>
    private static string GedContentType(string cle) =>
        Path.GetExtension(cle).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            ".xlsx" => ContentTypeXlsx,
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            _ => "application/octet-stream",
        };

    /// <summary>Manifest CSV de la GED (réécrit en fin de balayage) : miroir du GedIndex du dossier.</summary>
    private async Task EcrireManifestGedAsync(IStorage storage, Guid dossierId, string prefix, CancellationToken ct)
    {
        var fichiers = await db.GedIndexes.AsNoTracking()
            .Where(g => g.DossierId == dossierId)
            .OrderBy(g => g.Chemin).ThenBy(g => g.Nom).ThenBy(g => g.PlFileId)
            .ToListAsync(ct);

        var csv = new StringBuilder();
        csv.AppendLine("pl_file_id,nom,chemin_ged,s3_key,sha256,taille_octets,pl_updated_at");
        foreach (var fichier in fichiers)
        {
            csv.Append(fichier.PlFileId.ToString(CultureInfo.InvariantCulture)).Append(',')
               .Append(ChampCsv(fichier.Nom)).Append(',')
               .Append(ChampCsv(fichier.Chemin)).Append(',')
               .Append(ChampCsv(fichier.S3Key)).Append(',')
               .Append(fichier.Sha256).Append(',')
               .Append(fichier.TailleOctets.ToString(CultureInfo.InvariantCulture)).Append(',')
               .Append(fichier.PlUpdatedAtUtc?.ToString("O", CultureInfo.InvariantCulture)).AppendLine();
        }

        await storage.PutAsync(StorageKeys.GedManifest(prefix), Encoding.UTF8.GetBytes(csv.ToString()), "text/csv", ct);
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

    /// <summary>Bufferise un flux en mémoire sous plafond (Worker:MaxTailleFichierOctets, défaut
    /// 200 Mo) : longueur connue vérifiée AVANT de copier, sinon comptage pendant la copie et
    /// interruption au-delà (pas d'OOM, pas d'écriture partielle). L'appelant dispose le
    /// MemoryStream retourné ; le contenu s'obtient sans copie via GetBuffer().AsMemory(...).</summary>
    private async Task<MemoryStream> LireToutAsync(Stream flux, CancellationToken ct)
    {
        var plafond = workerOptions.Value.MaxTailleFichierOctets;
        if (flux.CanSeek && flux.Length > plafond)
            throw new InvalidOperationException(
                $"fichier trop volumineux ({flux.Length} octet(s), plafond {plafond}) : non sauvegardé.");

        var tampon = new MemoryStream();
        try
        {
            var lecture = new byte[81920];
            int lus;
            while ((lus = await flux.ReadAsync(lecture, ct)) > 0)
            {
                if (tampon.Length + lus > plafond)
                    throw new InvalidOperationException(
                        $"fichier trop volumineux (plus de {plafond} octet(s)) : téléchargement interrompu, non sauvegardé.");
                tampon.Write(lecture, 0, lus);
            }
            return tampon;
        }
        catch
        {
            await tampon.DisposeAsync();
            throw;
        }
    }
}
