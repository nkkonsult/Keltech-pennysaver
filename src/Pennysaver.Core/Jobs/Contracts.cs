namespace Pennysaver.Core.Jobs;

public enum BackupJobType { Backfill, Diff }

public sealed record BackupJob(Guid DossierId, BackupJobType Type, int? ExerciceAnnee = null);

/// <summary>File de jobs en mémoire (Channel), consommée séquentiellement par le JobRunner hébergé
/// dans le processus Web. L'état durable (RunReport, Checkpoint) vit en base, pas dans la file.</summary>
public interface IBackupJobQueue
{
    ValueTask EnqueueAsync(BackupJob job, CancellationToken ct = default);
    IAsyncEnumerable<BackupJob> DequeueAllAsync(CancellationToken ct);
    int EnAttente { get; }
}
