using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pennysaver.Core.Jobs;
using Pennysaver.Data;

namespace Pennysaver.Worker;

/// <summary>Planificateur nocturne : à l'heure configurée (Worker:HeureNocturne, défaut 2 h locale),
/// enfile pour chaque dossier actif un job Diff (changelog), plus un job Backfill si le backfill
/// est incomplet ou si un resync des pièces est requis. Boucle pilotée par TimeProvider (testable).</summary>
public sealed class NightlySchedulerHostedService(
    IBackupJobQueue file,
    IServiceScopeFactory scopeFactory,
    IOptions<WorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<NightlySchedulerHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Planificateur nocturne démarré (passe quotidienne à {Heure}, heure locale).",
            options.Value.HeureNocturne);
        while (!stoppingToken.IsCancellationRequested)
        {
            var maintenant = timeProvider.GetLocalNow();
            var prochaine = ProchaineEcheance(maintenant, options.Value.HeureNocturne);
            try
            {
                await Task.Delay(prochaine - maintenant, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await EnfilerJobsNocturnesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Échec de la passe de planification nocturne : {Message}. Nouvelle tentative à la prochaine échéance.", ex.Message);
            }
        }
    }

    /// <summary>Prochaine occurrence de l'heure nocturne STRICTEMENT après « maintenant ».
    /// Fonction pure, testable : à 01:00 → aujourd'hui 02:00 ; à 02:00 ou après → demain 02:00.</summary>
    public static DateTimeOffset ProchaineEcheance(DateTimeOffset maintenant, TimeSpan heureNocturne)
    {
        var candidate = new DateTimeOffset(maintenant.Date + heureNocturne, maintenant.Offset);
        return candidate > maintenant ? candidate : candidate.AddDays(1);
    }

    private async Task EnfilerJobsNocturnesAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PennysaverDbContext>();

        var dossiers = await db.Dossiers.AsNoTracking()
            .Where(d => d.Actif && d.Cabinet!.Actif && d.Cabinet.Client!.Actif)
            .Select(d => new { d.Id, d.BackfillTermine, d.ResyncPiecesRequis })
            .ToListAsync(ct);

        var nbJobs = 0;
        foreach (var dossier in dossiers)
        {
            await file.EnqueueAsync(new BackupJob(dossier.Id, BackupJobType.Diff), ct);
            nbJobs++;
            if (!dossier.BackfillTermine || dossier.ResyncPiecesRequis)
            {
                await file.EnqueueAsync(new BackupJob(dossier.Id, BackupJobType.Backfill), ct);
                nbJobs++;
            }
        }

        logger.LogInformation("Passe nocturne : {NbJobs} job(s) enfilé(s) pour {NbDossiers} dossier(s) actif(s).",
            nbJobs, dossiers.Count);
    }
}
