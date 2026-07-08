using Microsoft.Extensions.DependencyInjection;

namespace Pennysaver.Storage.S3;

public static class ServiceCollectionExtensions
{
    /// <summary>Enregistre IStorageFactory (AWSSDK.S3, endpoint custom, path-style, Object Lock).</summary>
    public static IServiceCollection AddPennysaverS3(this IServiceCollection services)
    {
        // TODO(agent-s3) : implémenter.
        return services;
    }
}
