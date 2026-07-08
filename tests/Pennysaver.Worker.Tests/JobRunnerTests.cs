using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Pennysaver.Core.Jobs;
using Pennysaver.Core.Monitoring;
using Pennysaver.Core.Services;

namespace Pennysaver.Worker.Tests;

public class JobRunnerTests
{
    [Fact]
    public async Task Runner_survit_a_un_job_en_echec_et_traite_le_suivant()
    {
        var file = new BackupJobQueue();
        var backfill = Substitute.For<IBackfillService>();
        var changelog = Substitute.For<IChangelogService>();

        backfill.RunAsync(Arg.Any<Guid>(), Arg.Any<BackfillOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Guid>(new InvalidOperationException("échec simulé")));
        var diffTraite = new TaskCompletionSource();
        changelog.RunAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                diffTraite.TrySetResult();
                return Task.FromResult(Guid.NewGuid());
            });

        var services = new ServiceCollection();
        services.AddScoped(_ => backfill);
        services.AddScoped(_ => changelog);
        await using var fournisseur = services.BuildServiceProvider();

        var runner = new JobRunnerHostedService(
            file, fournisseur.GetRequiredService<IServiceScopeFactory>(), NullLogger<JobRunnerHostedService>.Instance);

        var dossierId = Guid.NewGuid();
        await file.EnqueueAsync(new BackupJob(dossierId, BackupJobType.Backfill, ExerciceAnnee: 2023));
        await file.EnqueueAsync(new BackupJob(dossierId, BackupJobType.Diff));

        await runner.StartAsync(CancellationToken.None);
        await diffTraite.Task.WaitAsync(TimeSpan.FromSeconds(5)); // le 2e job passe malgré l'échec du 1er
        await runner.StopAsync(CancellationToken.None);

        await backfill.Received(1).RunAsync(dossierId,
            Arg.Is<BackfillOptions>(o => o.ExerciceAnnee == 2023), Arg.Any<CancellationToken>());
        await changelog.Received(1).RunAsync(dossierId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void AddPennysaverWorker_enregistre_tous_les_services()
    {
        var services = new ServiceCollection();
        services.AddPennysaverWorker();

        Assert.Contains(services, d => d.ServiceType == typeof(IBackupJobQueue) && d.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(services, d => d.ServiceType == typeof(IBackfillService) && d.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(services, d => d.ServiceType == typeof(IChangelogService) && d.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(services, d => d.ServiceType == typeof(IMonitoringQueries) && d.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(services, d => d.ServiceType == typeof(TimeProvider));
        Assert.Equal(2, services.Count(d => d.ServiceType == typeof(IHostedService)));

        // Idempotent (TryAdd) : un second appel ne double pas les enregistrements.
        services.AddPennysaverWorker();
        Assert.Equal(2, services.Count(d => d.ServiceType == typeof(IHostedService)));
        Assert.Single(services, d => d.ServiceType == typeof(IBackupJobQueue));
    }
}
