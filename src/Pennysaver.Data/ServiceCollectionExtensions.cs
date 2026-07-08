using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Pennysaver.Data;

public static class ServiceCollectionExtensions
{
    /// <summary>Enregistre le DbContext (provider postgres|sqlite selon Database:Provider) et
    /// l'ISecretProtector AES-GCM (clé maître : env PENNYSAVER_MASTER_KEY).</summary>
    public static IServiceCollection AddPennysaverData(this IServiceCollection services, IConfiguration configuration)
    {
        // TODO(agent-data) : implémenter — switch provider, DbContext, AesGcmSecretProtector,
        // initialiseur de migrations au démarrage.
        return services;
    }
}
