using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pennysaver.Core.Jobs;
using Pennysaver.Core.Services;

namespace Pennysaver.Worker;

/// <summary>Consomme la file de jobs séquentiellement (un job à la fois, V1). Chaque job
/// s'exécute dans son propre scope DI ; un try/catch global garantit qu'un job en échec
/// ne fait jamais tomber l'hôte (l'erreur est journalisée, le RunReport porte le détail).</summary>
public sealed class JobRunnerHostedService(
    IBackupJobQueue file,
    IServiceScopeFactory scopeFactory,
    ILogger<JobRunnerHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Exécuteur de jobs démarré (consommation séquentielle de la file).");
        await foreach (var job in file.DequeueAllAsync(stoppingToken))
        {
            try
            {
                logger.LogInformation("Job {Type} du dossier {DossierId} : démarrage.", job.Type, job.DossierId);
                await ExecuterJobAsync(job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // arrêt de l'hôte demandé
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Job {Type} du dossier {DossierId} en échec : {Message}. L'exécuteur continue.",
                    job.Type, job.DossierId, ex.Message);
            }
        }
    }

    private async Task ExecuterJobAsync(BackupJob job, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        switch (job.Type)
        {
            case BackupJobType.Backfill:
                var backfill = scope.ServiceProvider.GetRequiredService<IBackfillService>();
                await backfill.RunAsync(job.DossierId, new BackfillOptions(job.ExerciceAnnee), ct);
                break;
            case BackupJobType.Diff:
                var changelog = scope.ServiceProvider.GetRequiredService<IChangelogService>();
                await changelog.RunAsync(job.DossierId, ct);
                break;
            default:
                logger.LogWarning("Type de job inconnu : {Type}. Job ignoré.", job.Type);
                break;
        }
    }
}
