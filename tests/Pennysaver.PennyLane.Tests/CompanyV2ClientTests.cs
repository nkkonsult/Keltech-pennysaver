using System.Net;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane.Tests;

public class CompanyV2ClientTests
{
    private const string PageJson = """
    {
      "items": [
        {"id":555,"operation":"update","created_at":"2026-06-10T08:00:00Z",
         "updated_at":"2026-06-10T09:00:00Z","processed_at":"2026-06-10T09:00:05Z"}
      ],
      "has_more": true,
      "next_cursor": "cur+suivant=="
    }
    """;

    [Fact]
    public async Task Changelog_envoie_XCompanyId_et_start_date_ISO8601_complet()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK, PageJson));
        var client = TestHelpers.V2(handler);

        var page = await client.GetChangelogPageAsync(
            123, "ledger_entry_lines", new DateTimeOffset(2026, 6, 10, 0, 0, 0, TimeSpan.Zero), cursor: null);

        var requete = handler.Requetes[0];
        Assert.Equal("123", requete.CompanyId);
        Assert.Equal("Bearer token-de-test", requete.Autorisation);
        Assert.EndsWith("/changelogs/ledger_entry_lines", requete.Uri.AbsolutePath);
        Assert.StartsWith("https://app.pennylane.com/api/external/v2/", requete.Uri.ToString());

        // Date-time COMPLET exigé (une date seule → 400 côté API).
        var query = TestHelpers.Query(requete.Uri);
        Assert.Equal("2026-06-10T00:00:00Z", query["start_date"]);
        Assert.False(query.ContainsKey("cursor"));

        // Assemblage de la page.
        Assert.True(page.HasMore);
        Assert.Equal("cur+suivant==", page.NextCursor);
        var item = Assert.Single(page.Items);
        Assert.Equal(555, item.Id);
        Assert.Equal("update", item.Operation);
        Assert.Equal(new DateTimeOffset(2026, 6, 10, 8, 0, 0, TimeSpan.Zero), item.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 6, 10, 9, 0, 0, TimeSpan.Zero), item.UpdatedAt);
        Assert.Equal(new DateTimeOffset(2026, 6, 10, 9, 0, 5, TimeSpan.Zero), item.ProcessedAt);
    }

    [Fact]
    public async Task Changelog_start_date_non_utc_est_convertie_en_utc()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK,
            """{"items":[],"has_more":false,"next_cursor":null}"""));
        var client = TestHelpers.V2(handler);

        await client.GetChangelogPageAsync(
            123, "transactions", new DateTimeOffset(2026, 6, 10, 2, 0, 0, TimeSpan.FromHours(2)), cursor: null);

        var query = TestHelpers.Query(handler.Requetes[0].Uri);
        Assert.Equal("2026-06-10T00:00:00Z", query["start_date"]);
    }

    [Fact]
    public async Task Changelog_cursor_url_encode_et_exclusif_de_start_date()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK,
            """{"items":[],"has_more":false,"next_cursor":null}"""));
        var client = TestHelpers.V2(handler);

        // startDate fourni EN PLUS du cursor : le cursor doit gagner, start_date ne doit pas partir.
        await client.GetChangelogPageAsync(123, "customers", DateTimeOffset.UtcNow, cursor: "abc+/=fin");

        var requete = handler.Requetes[0];
        Assert.Contains("cursor=abc%2B%2F%3Dfin", requete.Uri.Query);

        var query = TestHelpers.Query(requete.Uri);
        Assert.Equal("abc+/=fin", query["cursor"]);
        Assert.False(query.ContainsKey("start_date"));
    }

    [Fact]
    public async Task Changelog_page_finale_has_more_false_et_cursor_null()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK,
            """{"items":[{"id":1,"operation":"insert"}],"has_more":false,"next_cursor":null}"""));
        var client = TestHelpers.V2(handler);

        var page = await client.GetChangelogPageAsync(123, "suppliers", null, null);

        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);
        var item = Assert.Single(page.Items);
        Assert.Equal("insert", item.Operation);
        Assert.Null(item.ProcessedAt);

        // Ni cursor ni start_date fournis → aucune query string.
        Assert.Equal(string.Empty, handler.Requetes[0].Uri.Query);
    }

    [Fact]
    public async Task Changelog_422_start_date_trop_ancienne_leve_PennyLaneApiException_EstTropAncien()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(
            HttpStatusCode.UnprocessableEntity, """{"error":"Start date is too old"}"""));
        var client = TestHelpers.V2(handler);

        var ex = await Assert.ThrowsAsync<PennyLaneApiException>(() =>
            client.GetChangelogPageAsync(123, "ledger_entry_lines",
                DateTimeOffset.UtcNow.AddDays(-40), cursor: null));

        Assert.Equal(422, ex.StatusCode);
        Assert.True(ex.EstTropAncien);
        Assert.Contains("Start date is too old", ex.Message);
        Assert.Single(handler.Requetes); // 4xx : pas de retry
    }
}
