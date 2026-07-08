using Microsoft.Extensions.DependencyInjection;

namespace Pennysaver.PennyLane;

public static class ServiceCollectionExtensions
{
    /// <summary>Enregistre IPennyLaneClientFactory (clients Firm v1 + Company v2, limiteur par token).</summary>
    public static IServiceCollection AddPennysaverPennyLane(this IServiceCollection services)
    {
        // TODO(agent-pennylane) : implémenter — HttpClient nommés, factory, registre de limiteurs par token.
        return services;
    }
}
