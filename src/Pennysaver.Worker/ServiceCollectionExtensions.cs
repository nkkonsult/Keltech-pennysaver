using Microsoft.Extensions.DependencyInjection;

namespace Pennysaver.Worker;

public static class ServiceCollectionExtensions
{
    /// <summary>Enregistre IBackfillService, IChangelogService, IBackupJobQueue, IMonitoringQueries
    /// et les HostedServices (JobRunner + planificateur nocturne).</summary>
    public static IServiceCollection AddPennysaverWorker(this IServiceCollection services)
    {
        // TODO(agent-worker) : implémenter.
        return services;
    }
}
