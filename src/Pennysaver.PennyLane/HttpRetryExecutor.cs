using System.Threading.RateLimiting;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane;

/// <summary>Exécution HTTP commune : acquisition du limiteur par token AVANT chaque tentative,
/// 429 honoré (retry-after, max 5 tentatives), 5xx réessayé (2 retries, backoff court),
/// autres 4xx → PennyLaneApiException(status, corps).</summary>
internal static class HttpRetryExecutor
{
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        RateLimiter? limiteur,
        PennyLaneOptions options,
        Func<HttpRequestMessage> fabriqueRequete,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        var tentatives429 = 0;
        var tentatives5xx = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (limiteur is not null)
            {
                // Un permis PAR tentative : un retry est bien une nouvelle requête côté PennyLane.
                using var bail = await limiteur.AcquireAsync(1, ct).ConfigureAwait(false);
                if (!bail.IsAcquired)
                {
                    throw new InvalidOperationException(
                        "Limiteur de débit PennyLane : file d'attente saturée, permis refusé.");
                }
            }

            using var requete = fabriqueRequete();
            var reponse = await http.SendAsync(requete, completionOption, ct).ConfigureAwait(false);

            if ((int)reponse.StatusCode == 429)
            {
                tentatives429++;
                if (tentatives429 >= options.Max429Tentatives)
                {
                    var corps = await LireCorpsSansEchecAsync(reponse, ct).ConfigureAwait(false);
                    reponse.Dispose();
                    throw new PennyLaneApiException(429, string.IsNullOrEmpty(corps)
                        ? $"Trop de requêtes : {options.Max429Tentatives} tentatives épuisées."
                        : corps);
                }

                var attente = reponse.Headers.RetryAfter?.Delta ?? options.RetryAfterParDefaut;
                reponse.Dispose();
                if (attente > TimeSpan.Zero)
                {
                    await Task.Delay(attente, ct).ConfigureAwait(false);
                }

                continue;
            }

            if ((int)reponse.StatusCode >= 500)
            {
                tentatives5xx++;
                if (tentatives5xx > options.Max5xxRetries)
                {
                    var corps = await LireCorpsSansEchecAsync(reponse, ct).ConfigureAwait(false);
                    var statut = (int)reponse.StatusCode;
                    reponse.Dispose();
                    throw new PennyLaneApiException(statut, corps);
                }

                reponse.Dispose();
                await Task.Delay(options.Retry5xxDelaiBase * tentatives5xx, ct).ConfigureAwait(false);
                continue;
            }

            if (!reponse.IsSuccessStatusCode)
            {
                var corps = await LireCorpsSansEchecAsync(reponse, ct).ConfigureAwait(false);
                var statut = (int)reponse.StatusCode;
                reponse.Dispose();
                throw new PennyLaneApiException(statut, corps);
            }

            return reponse;
        }
    }

    private static async Task<string> LireCorpsSansEchecAsync(HttpResponseMessage reponse, CancellationToken ct)
    {
        try
        {
            return await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }
}
