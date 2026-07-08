using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pennysaver.Core.Storage;

namespace Pennysaver.Storage.S3;

public static class ServiceCollectionExtensions
{
    /// <summary>Enregistre IStorageFactory (AWSSDK.S3, endpoint custom, path-style, Object Lock).</summary>
    public static IServiceCollection AddPennysaverS3(this IServiceCollection services)
    {
        // La factory est sans état : un singleton suffit. TryAdd = idempotent, n'écrase pas
        // un enregistrement posé par l'hôte (tests, remplacement).
        services.TryAddSingleton<IStorageFactory, S3StorageFactory>();
        return services;
    }
}
