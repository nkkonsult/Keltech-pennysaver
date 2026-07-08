using Pennysaver.Core.Jobs;

namespace Pennysaver.Worker.Tests;

public class BackupJobQueueTests
{
    [Fact]
    public async Task File_fifo_et_compteur_exact()
    {
        var file = new BackupJobQueue();
        var job1 = new BackupJob(Guid.NewGuid(), BackupJobType.Backfill, ExerciceAnnee: 2023);
        var job2 = new BackupJob(Guid.NewGuid(), BackupJobType.Diff);
        var job3 = new BackupJob(Guid.NewGuid(), BackupJobType.Backfill);

        Assert.Equal(0, file.EnAttente);
        await file.EnqueueAsync(job1);
        await file.EnqueueAsync(job2);
        await file.EnqueueAsync(job3);
        Assert.Equal(3, file.EnAttente);

        using var cts = new CancellationTokenSource();
        var recus = new List<BackupJob>();
        await foreach (var job in file.DequeueAllAsync(cts.Token))
        {
            recus.Add(job);
            if (recus.Count == 3) break;
        }

        Assert.Equal(new[] { job1, job2, job3 }, recus); // ordre FIFO strict
        Assert.Equal(0, file.EnAttente);
    }

    [Fact]
    public async Task Compteur_decremente_au_fil_du_defilement()
    {
        var file = new BackupJobQueue();
        await file.EnqueueAsync(new BackupJob(Guid.NewGuid(), BackupJobType.Diff));
        await file.EnqueueAsync(new BackupJob(Guid.NewGuid(), BackupJobType.Diff));

        using var cts = new CancellationTokenSource();
        await using var iterateur = file.DequeueAllAsync(cts.Token).GetAsyncEnumerator();

        Assert.True(await iterateur.MoveNextAsync());
        Assert.Equal(1, file.EnAttente);
        Assert.True(await iterateur.MoveNextAsync());
        Assert.Equal(0, file.EnAttente);
        cts.Cancel();
    }
}
