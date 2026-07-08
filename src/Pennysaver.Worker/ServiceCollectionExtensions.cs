using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pennysaver.Core.Jobs;
using Pennysaver.Core.Monitoring;
using Pennysaver.Core.Services;

namespace Pennysaver.Worker;

public static class ServiceCollectionExtensions
{
    /// <summary>Enregistre IBackfillService, IChangelogService, IBackupJobQueue, IMonitoringQueries
    /// et les HostedServices (JobRunner + planificateur nocturne). Options : section « Worker »
    /// (Worker:HeureNocturne, défaut 02:00). TimeProvider.System par défaut (remplaçable en test).</summary>
    public static IServiceCollection AddPennysaverWorker(this IServiceCollection services)
    {
        services.AddOptions<WorkerOptions>().BindConfiguration(WorkerOptions.Section);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IBackupJobQueue, BackupJobQueue>();
        services.TryAddScoped<IBackfillService, BackfillService>();
        services.TryAddScoped<IChangelogService, ChangelogService>();
        services.TryAddScoped<IMonitoringQueries, MonitoringQueries>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, JobRunnerHostedService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, NightlySchedulerHostedService>());

        return services;
    }
}
