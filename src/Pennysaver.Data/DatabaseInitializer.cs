using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pennysaver.Core.Security;

namespace Pennysaver.Data;

/// <summary>Initialise la base au démarrage de l'hôte :
/// PostgreSQL → application des migrations versionnées (MigrateAsync) ;
/// SQLite → création du schéma depuis le modèle (EnsureCreatedAsync).
/// Injecte ISecretProtector pour forcer la validation de la clé maître dès le démarrage
/// (PENNYSAVER_MASTER_KEY absente/invalide → échec immédiat, pas au premier chiffrement).</summary>
public sealed class DatabaseInitializer(
    IDbContextFactory<PennysaverDbContext> dbFactory,
    ISecretProtector secretProtector,
    ILogger<DatabaseInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _ = secretProtector; // résolu → clé maître déjà validée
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
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
