using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pennysaver.Core.Security;
using Pennysaver.Data.Security;

namespace Pennysaver.Data;

public static class ServiceCollectionExtensions
{
    /// <summary>Enregistre la couche données Pennysaver :
    /// - DbContext + IDbContextFactory (AddDbContextFactory enregistre AUSSI le contexte scoped,
    ///   requis par Blazor Server côté Web et par les services du Worker) ;
    /// - provider selon Database:Provider ("postgres" par défaut → Npgsql avec retry ; "sqlite") ;
    /// - ISecretProtector AES-256-GCM (clé maître : PENNYSAVER_MASTER_KEY, base64 de 32 octets) ;
    /// - HostedService d'initialisation (migrations Npgsql / EnsureCreated SQLite) au démarrage.</summary>
    public static IServiceCollection AddPennysaverData(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        string provider = configuration["Database:Provider"] ?? "postgres";

        services.AddDbContextFactory<PennysaverDbContext>(options =>
        {
            string? connectionString = configuration.GetConnectionString("Db");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "La chaîne de connexion ConnectionStrings:Db est absente. " +
                    "Définissez-la dans la configuration (appsettings ou variable d'environnement ConnectionStrings__Db).");
            }

            switch (provider.Trim().ToLowerInvariant())
            {
                case "postgres" or "postgresql":
                    options.UseNpgsql(connectionString, npgsql => npgsql.EnableRetryOnFailure());
                    break;
                case "sqlite":
                    options.UseSqlite(connectionString);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Provider de base de données inconnu : « {provider} » (Database:Provider). " +
                        "Valeurs supportées : postgres (défaut), sqlite.");
            }
        });

        // Clé maître validée à la première résolution ; le HostedService d'initialisation
        // la résout au démarrage → échec immédiat et actionnable si absente/invalide.
        services.TryAddSingleton<ISecretProtector>(_ => new AesGcmSecretProtector(MasterKey.Lire(configuration)));

        services.AddHostedService<DatabaseInitializer>();

        return services;
    }
}
