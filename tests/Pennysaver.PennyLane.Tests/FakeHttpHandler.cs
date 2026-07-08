using System.Net;
using System.Text;
using System.Threading.RateLimiting;

namespace Pennysaver.PennyLane.Tests;

/// <summary>Requête capturée par le handler fake (contenu lu immédiatement : les HttpRequestMessage
/// sont disposés par le client après envoi).</summary>
public sealed record RequeteCapturee(
    HttpMethod Methode,
    Uri Uri,
    string? Corps,
    string? Autorisation,
    string? CompanyId,
    string Accept);

/// <summary>Handler HTTP fake : aucun réseau. Le répondeur reçoit (requête, index global 0-based).</summary>
public sealed class FakeHttpHandler(Func<HttpRequestMessage, int, HttpResponseMessage> repondeur) : HttpMessageHandler
{
    private readonly Lock _verrou = new();

    public List<RequeteCapturee> Requetes { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var corps = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);

        int index;
        lock (_verrou)
        {
            Requetes.Add(new RequeteCapturee(
                request.Method,
                request.RequestUri!,
                corps,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Company-Id", out var ids) ? string.Join(",", ids) : null,
                request.Headers.Accept.ToString()));
            index = Requetes.Count - 1;
        }

        return repondeur(request, index);
    }

    public static HttpResponseMessage Json(HttpStatusCode statut, string json, params (string Nom, string Valeur)[] entetes)
    {
        var reponse = new HttpResponseMessage(statut)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        foreach (var (nom, valeur) in entetes)
        {
            reponse.Headers.TryAddWithoutValidation(nom, valeur);
        }

        return reponse;
    }
}

internal static class TestHelpers
{
    /// <summary>Options rapides pour les tests (backoff 5xx ~1 ms, retry-after par défaut 1 ms).</summary>
    public static PennyLaneOptions Options() => new()
    {
        Retry5xxDelaiBase = TimeSpan.FromMilliseconds(1),
        RetryAfterParDefaut = TimeSpan.FromMilliseconds(1),
    };

    /// <summary>Limiteur permissif : n'introduit aucune attente dans les tests.</summary>
    public static RateLimiter Limiteur() => new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
    {
        PermitLimit = 10_000,
        Window = TimeSpan.FromSeconds(5),
        SegmentsPerWindow = 5,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        QueueLimit = 10_000,
        AutoReplenishment = true,
    });

    public static FirmV1Client Firm(FakeHttpHandler handler, PennyLaneOptions? options = null)
    {
        var client = new HttpClient(handler);
        return new FirmV1Client(client, client, "token-de-test", Limiteur(), options ?? Options());
    }

    public static CompanyV2Client V2(FakeHttpHandler handler, PennyLaneOptions? options = null) =>
        new(new HttpClient(handler), "token-de-test", Limiteur(), options ?? Options());

    /// <summary>Décompose la query string d'une Uri en dictionnaire décodé.</summary>
    public static Dictionary<string, string> Query(Uri uri)
    {
        var resultat = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var paire in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = paire.IndexOf('=');
            if (i < 0)
            {
                resultat[Uri.UnescapeDataString(paire)] = string.Empty;
            }
            else
            {
                resultat[Uri.UnescapeDataString(paire[..i])] = Uri.UnescapeDataString(paire[(i + 1)..]);
            }
        }

        return resultat;
    }
}
