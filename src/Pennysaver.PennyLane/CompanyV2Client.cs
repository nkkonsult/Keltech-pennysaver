using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.RateLimiting;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane;

/// <summary>Client Company API v2 (base /api/external/v2). Même token Bearer que la Firm v1,
/// MÊME limiteur (le rate limit PennyLane est par token, toutes APIs confondues),
/// header X-Company-Id obligatoire (sans lui → 400).</summary>
public sealed class CompanyV2Client : ICompanyV2Client
{
    private readonly HttpClient _api;
    private readonly string _token;
    private readonly RateLimiter _limiteur;
    private readonly PennyLaneOptions _options;
    private readonly string _base;

    public CompanyV2Client(HttpClient apiClient, string token, RateLimiter limiteur, PennyLaneOptions options)
    {
        _api = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        ArgumentException.ThrowIfNullOrEmpty(token);
        _token = token;
        _limiteur = limiteur ?? throw new ArgumentNullException(nameof(limiteur));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _base = options.V2BaseUrl.TrimEnd('/');
    }

    public async Task<PlChangelogPage> GetChangelogPageAsync(
        long companyId, string resource, DateTimeOffset? startDate, string? cursor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);

        var url = $"{_base}/changelogs/{Uri.EscapeDataString(resource)}";
        if (!string.IsNullOrEmpty(cursor))
        {
            // Curseur fourni → EXCLUSIF de start_date (prouvé POC), url-encodé.
            url += $"?cursor={Uri.EscapeDataString(cursor)}";
        }
        else if (startDate is not null)
        {
            // L'API exige un date-time ISO 8601 COMPLET (une date seule → 400).
            var dateTexte = startDate.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            url += $"?start_date={Uri.EscapeDataString(dateTexte)}";
        }

        using var reponse = await HttpRetryExecutor.SendAsync(
            _api, _limiteur, _options,
            () =>
            {
                var requete = new HttpRequestMessage(HttpMethod.Get, url);
                requete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                requete.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                requete.Headers.Add("X-Company-Id", companyId.ToString(CultureInfo.InvariantCulture));
                return requete;
            },
            HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);

        var texte = await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(texte);
        return PlJsonParser.ChangelogPage(doc.RootElement);
    }
}
