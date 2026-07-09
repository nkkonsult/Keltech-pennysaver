using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane;

/// <summary>Client Firm API v1 (base /api/external/firm/v1), lié à UN token.
/// Le limiteur (25 req / 5 s PAR TOKEN) est acquis avant chaque appel API —
/// pas pour DownloadAsync (URL présignée, hors quota token).</summary>
public sealed class FirmV1Client : IFirmV1Client
{
    private readonly HttpClient _api;
    private readonly HttpClient _telechargement;
    private readonly string _token;
    private readonly RateLimiter _limiteur;
    private readonly PennyLaneOptions _options;
    private readonly string _base;

    public FirmV1Client(HttpClient apiClient, HttpClient downloadClient, string token, RateLimiter limiteur, PennyLaneOptions options)
    {
        _api = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _telechargement = downloadClient ?? throw new ArgumentNullException(nameof(downloadClient));
        ArgumentException.ThrowIfNullOrEmpty(token);
        _token = token;
        _limiteur = limiteur ?? throw new ArgumentNullException(nameof(limiteur));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _base = options.FirmBaseUrl.TrimEnd('/');
    }

    public async Task<PlPage<PlCompanySummary>> ListCompaniesPageAsync(int page, int perPage, CancellationToken ct = default)
    {
        using var doc = await ObtenirJsonAsync($"{_base}/companies?page={page}&per_page={perPage}", ct).ConfigureAwait(false);
        return PlJsonParser.PageCompanies(doc.RootElement);
    }

    public async Task<IReadOnlyList<PlFiscalYear>> GetFiscalYearsAsync(long companyId, CancellationToken ct = default)
    {
        using var doc = await ObtenirJsonAsync($"{_base}/companies/{companyId}/fiscal_years", ct).ConfigureAwait(false);
        return PlJsonParser.FiscalYears(doc.RootElement);
    }

    public async Task<PlFecExportJob> CreateFecExportAsync(long companyId, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct = default)
    {
        using var doc = await PosterExportAsync(
            $"{_base}/companies/{companyId}/exports/fecs", periodStart, periodEnd, ct).ConfigureAwait(false);
        return PlJsonParser.FecExportJob(doc.RootElement);
    }

    public async Task<PlFecExportJob> GetFecExportAsync(long companyId, long exportId, CancellationToken ct = default)
    {
        using var doc = await ObtenirJsonAsync($"{_base}/companies/{companyId}/exports/fecs/{exportId}", ct).ConfigureAwait(false);
        return PlJsonParser.FecExportJob(doc.RootElement);
    }

    public async Task<PlCursorPage<PlDmsFile>> GetDmsFilesPageAsync(long companyId, string? cursor, int limit = 100, CancellationToken ct = default)
    {
        var url = $"{_base}/companies/{companyId}/dms/files?limit={limit}";
        if (!string.IsNullOrEmpty(cursor))
        {
            url += $"&cursor={Uri.EscapeDataString(cursor)}";
        }

        using var doc = await ObtenirJsonAsync(url, ct).ConfigureAwait(false);
        return PlJsonParser.DmsFilesPage(doc.RootElement);
    }

    public async Task<PlFecExportJob> CreateAglExportAsync(long companyId, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct = default)
    {
        // NE PAS envoyer "mode" (optionnel, défaut in_line) — prouvé le 09/07/2026 (docs/03 §9).
        using var doc = await PosterExportAsync(
            $"{_base}/companies/{companyId}/exports/analytical_general_ledgers", periodStart, periodEnd, ct).ConfigureAwait(false);
        return PlJsonParser.AglExportJob(doc.RootElement);
    }

    public async Task<PlFecExportJob> GetAglExportAsync(long companyId, long exportId, CancellationToken ct = default)
    {
        using var doc = await ObtenirJsonAsync(
            $"{_base}/companies/{companyId}/exports/analytical_general_ledgers/{exportId}", ct).ConfigureAwait(false);
        return PlJsonParser.AglExportJob(doc.RootElement);
    }

    public async Task<PlPage<PlLedgerEntry>> GetLedgerEntriesPageAsync(long companyId, int page, int perPage, CancellationToken ct = default)
    {
        using var doc = await ObtenirJsonAsync($"{_base}/companies/{companyId}/ledger_entries?page={page}&per_page={perPage}", ct).ConfigureAwait(false);
        return PlJsonParser.PageLedgerEntries(doc.RootElement);
    }

    public Task<JsonDocument> GetRawAsync(long companyId, string resource, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        return ObtenirJsonAsync($"{_base}/companies/{companyId}/{Uri.EscapeDataString(resource)}", ct);
    }

    public async Task<Stream> DownloadAsync(string presignedUrl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(presignedUrl);

        // SANS header Authorization (prouvé POC : Rails ActiveStorage redirige, le Bearer fait échouer).
        // Pas de limiteur non plus : l'URL présignée ne consomme pas le quota du token.
        // Un éventuel 429 au téléchargement reste géré par l'exécuteur.
        var reponse = await HttpRetryExecutor.SendAsync(
            _telechargement, limiteur: null, _options,
            () => new HttpRequestMessage(HttpMethod.Get, presignedUrl),
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        // La réponse n'est pas disposée ici : fermer le Stream retourné libère la connexion.
        return await reponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
    }

    /// <summary>POST d'un export asynchrone (FEC ou AGL) : corps STRICTEMENT {period_start, period_end}.
    /// ATTENTION (prouvé POC) : tout paramètre body inconnu → 400. On n'envoie RIEN d'autre.</summary>
    private async Task<JsonDocument> PosterExportAsync(string url, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct)
    {
        var corps = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["period_start"] = periodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["period_end"] = periodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        });

        using var reponse = await HttpRetryExecutor.SendAsync(
            _api, _limiteur, _options,
            () =>
            {
                var requete = CreerRequeteApi(HttpMethod.Post, url);
                requete.Content = new StringContent(corps, Encoding.UTF8, "application/json");
                return requete;
            },
            HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);

        return await ParserAsync(reponse, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ObtenirJsonAsync(string url, CancellationToken ct)
    {
        using var reponse = await HttpRetryExecutor.SendAsync(
            _api, _limiteur, _options,
            () => CreerRequeteApi(HttpMethod.Get, url),
            HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);

        return await ParserAsync(reponse, ct).ConfigureAwait(false);
    }

    private HttpRequestMessage CreerRequeteApi(HttpMethod methode, string url)
    {
        var requete = new HttpRequestMessage(methode, url);
        requete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        requete.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return requete;
    }

    private static async Task<JsonDocument> ParserAsync(HttpResponseMessage reponse, CancellationToken ct)
    {
        var texte = await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(texte);
        }
        catch (JsonException ex)
        {
            throw new PennyLaneApiException((int)reponse.StatusCode, $"Réponse JSON invalide : {ex.Message}");
        }
    }
}
