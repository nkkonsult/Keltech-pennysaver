using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Pennysaver.Core.Jobs;

namespace Pennysaver.Worker;

/// <summary>File de jobs en mémoire : Channel non borné, FIFO, consommée séquentiellement
/// par le <see cref="JobRunnerHostedService"/>. Singleton. <see cref="EnAttente"/> est un
/// compteur fiable (incrémenté à l'enfilage, décrémenté au défilage).</summary>
public sealed class BackupJobQueue : IBackupJobQueue
{
    private readonly Channel<BackupJob> _canal = Channel.CreateUnbounded<BackupJob>(
        new UnboundedChannelOptions { SingleReader = true });

    private int _enAttente;

    public int EnAttente => Volatile.Read(ref _enAttente);

    public async ValueTask EnqueueAsync(BackupJob job, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _enAttente);
        try
        {
            await _canal.Writer.WriteAsync(job, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Decrement(ref _enAttente);
            throw;
        }
    }

    public async IAsyncEnumerable<BackupJob> DequeueAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var job in _canal.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            Interlocked.Decrement(ref _enAttente);
            yield return job;
        }
    }
}
