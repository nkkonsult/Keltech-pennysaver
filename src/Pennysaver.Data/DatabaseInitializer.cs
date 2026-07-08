using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pennysaver.Core.Security;

namespace Pennysaver.Data;

/// <summary>Initialise la base au démarrage de l'hôte :
/// PostgreSQL → application des migrations versionnées (MigrateAsync) ;
/// SQLite → création du schéma depuis le modèle (EnsureCreatedAsync).
/// Injecte ISecretProtector pour forcer la validation de la clé maître dès le démarrage
/// (PENNYSAVER_MASTER_KEY absente/invalide → échec immédiat, pas au premier chiffrement).
/// Exécute ensuite un « canari » : tente de déchiffrer un secret existant pour détecter
/// une rotation/mauvaise clé maître et la logger explicitement (sans bloquer le démarrage).</summary>
public sealed class DatabaseInitializer(
    IDbContextFactory<PennysaverDbContext> dbFactory,
    ISecretProtector secretProtector,
    ILogger<DatabaseInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _ = secretProtector; // résolu → clé maître déjà validée (format)
        logger.LogInformation("Clé maître de chiffrement validée.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        if (db.Database.IsNpgsql())
        {
            logger.LogInformation("Initialisation de la base PostgreSQL : application des migrations…");
            await db.Database.MigrateAsync(cancellationToken);
            logger.LogInformation("Migrations PostgreSQL appliquées, base prête.");
        }
        else if (db.Database.IsSqlite())
        {
            logger.LogInformation("Initialisation de la base SQLite : création du schéma si absent…");
            await db.Database.EnsureCreatedAsync(cancellationToken);
            logger.LogInformation("Schéma SQLite prêt.");
        }
        else
        {
            throw new InvalidOperationException(
                $"Provider de base de données non géré par l'initialisation : {db.Database.ProviderName}. " +
                "Providers supportés : postgres, sqlite.");
        }

        // Canari : détecter une clé maître qui ne correspond pas aux secrets déjà en base
        // (rotation de clé, mauvaise variable d'environnement). Ne bloque jamais le démarrage :
        // l'UI doit rester disponible pour re-saisir les secrets.
        await VerifierCoherenceCleMaitreAsync(db, secretProtector, logger, cancellationToken);
    }

    /// <summary>Canari de cohérence de la clé maître : cherche UN secret chiffré existant
    /// (premier Cabinet.TokenChiffre non vide, sinon premier S3Config.AccessKeyChiffre non vide)
    /// et tente de le déchiffrer. Base sans secret → true (rien à vérifier).
    /// Échec cryptographique → log CRITICAL explicite et retourne false, sans propager l'exception.
    /// Le clair déchiffré n'est jamais loggé ni retourné.</summary>
    public static async Task<bool> VerifierCoherenceCleMaitreAsync(
        PennysaverDbContext db,
        ISecretProtector protector,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        // NB : le filtre « non vide » est évalué côté client (streaming, arrêt au premier trouvé) :
        // byte[].Length ne se traduit pas en SQL sur tous les providers (SQLite notamment).
        byte[]? canari = await PremierNonVideAsync(
            db.Cabinets.AsNoTracking().OrderBy(c => c.Id).Select(c => c.TokenChiffre),
            cancellationToken);

        canari ??= await PremierNonVideAsync(
            db.S3Configs.AsNoTracking().OrderBy(s => s.Id).Select(s => s.AccessKeyChiffre),
            cancellationToken);

        if (canari is null)
        {
            // Base vide (aucun secret chiffré) : rien à vérifier.
            return true;
        }

        try
        {
            _ = protector.Unprotect(canari); // clair jamais loggé, jamais retourné
            return true;
        }
        catch (CryptographicException)
        {
            logger.LogCritical(
                "Échec de déchiffrement d'un secret existant : PENNYSAVER_MASTER_KEY ne correspond pas " +
                "à la clé qui a chiffré les données en base (rotation de clé ? mauvaise variable " +
                "d'environnement ?). Les sauvegardes échoueront tant que la bonne clé n'est pas restaurée.");
            return false;
        }
    }

    private static async Task<byte[]?> PremierNonVideAsync(
        IQueryable<byte[]> source, CancellationToken cancellationToken)
    {
        await foreach (byte[] valeur in source.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (valeur is { Length: > 0 })
            {
                return valeur;
            }
        }

        return null;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
