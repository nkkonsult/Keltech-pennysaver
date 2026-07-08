using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace Pennysaver.PennyLane;

/// <summary>Registre partagé (singleton) des limiteurs de débit PennyLane, UN limiteur PAR TOKEN
/// (le rate limit est par token, pas par IP : 25 req / 5 s — prouvé POC).
/// Deux clients créés avec le même token partagent la même instance.</summary>
public interface ITokenRateLimiterRegistry
{
    RateLimiter GetLimiter(string token);
}

public sealed class TokenRateLimiterRegistry : ITokenRateLimiterRegistry, IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<RateLimiter>> _limiteurs = new(StringComparer.Ordinal);
    private readonly Func<RateLimiter> _fabrique;

    public TokenRateLimiterRegistry() : this(CreerLimiteurParDefaut) { }

    /// <summary>Fabrique injectable (tests : petites limites). Par défaut : fenêtre glissante 25 req / 5 s.</summary>
    public TokenRateLimiterRegistry(Func<RateLimiter> fabriqueLimiteur)
    {
        _fabrique = fabriqueLimiteur ?? throw new ArgumentNullException(nameof(fabriqueLimiteur));
    }

    public RateLimiter GetLimiter(string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        // Lazy : garantit UNE seule instance créée par token même en cas de course.
        return _limiteurs.GetOrAdd(token, _ => new Lazy<RateLimiter>(_fabrique)).Value;
    }

    private static RateLimiter CreerLimiteurParDefaut() => new SlidingWindowRateLimiter(
        new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 25,
            Window = TimeSpan.FromSeconds(5),
            SegmentsPerWindow = 5,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 10_000, // file FIFO généreuse : on préfère attendre que rejeter
            AutoReplenishment = true,
        });

    public void Dispose()
    {
        foreach (var paresseux in _limiteurs.Values)
        {
            if (paresseux.IsValueCreated)
            {
                paresseux.Value.Dispose();
            }
        }

        _limiteurs.Clear();
    }
}
