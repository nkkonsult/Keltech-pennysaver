using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane;

public static class ServiceCollectionExtensions
{
    /// <summary>Enregistre IPennyLaneClientFactory (clients Firm v1 + Company v2, limiteur par token).
    /// TryAdd partout : composable, appelable plusieurs fois sans écraser une inscription existante.</summary>
    public static IServiceCollection AddPennysaverPennyLane(
        this IServiceCollection services,
        Action<PennyLaneOptions>? configure = null)
    {
        services.AddOptions();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.AddHttpClient();

        // Client des appels API : le Bearer est posé PAR REQUÊTE (un HttpClient sert tous les tokens).
        services.AddHttpClient(PennyLaneHttpClientNames.Api);

        // Client des téléchargements présignés : jamais d'Authorization, timeout large (FEC/PDF, 5 min).
        services.AddHttpClient(PennyLaneHttpClientNames.Download,
            client => client.Timeout = TimeSpan.FromMinutes(5));

        services.TryAddSingleton<ITokenRateLimiterRegistry, TokenRateLimiterRegistry>();
        services.TryAddSingleton<IPennyLaneClientFactory, PennyLaneClientFactory>();

        return services;
    }
}
