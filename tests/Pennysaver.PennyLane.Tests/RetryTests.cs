using System.Diagnostics;
using System.Net;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane.Tests;

public class RetryTests
{
    [Fact]
    public async Task Un_429_attend_le_retry_after_puis_reussit()
    {
        var handler = new FakeHttpHandler((_, i) => i == 0
            ? FakeHttpHandler.Json(HttpStatusCode.TooManyRequests, "{}", ("Retry-After", "1"))
            : FakeHttpHandler.Json(HttpStatusCode.OK, """{"items":[]}"""));
        var client = TestHelpers.Firm(handler);

        var chrono = Stopwatch.StartNew();
        var page = await client.ListCompaniesPageAsync(1, 20);
        chrono.Stop();

        Assert.Equal(2, handler.Requetes.Count);
        Assert.Empty(page.Items);
        // retry-after: 1 s honoré (marge : horloges Windows).
        Assert.True(chrono.Elapsed >= TimeSpan.FromMilliseconds(900),
            $"Attendu >= 900 ms, mesuré {chrono.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Des_429_persistants_epuisent_les_5_tentatives_puis_levent()
    {
        var handler = new FakeHttpHandler((_, _) =>
            FakeHttpHandler.Json(HttpStatusCode.TooManyRequests, """{"error":"rate limited"}""", ("Retry-After", "0")));
        var client = TestHelpers.Firm(handler);

        var ex = await Assert.ThrowsAsync<PennyLaneApiException>(() => client.ListCompaniesPageAsync(1, 20));

        Assert.Equal(429, ex.StatusCode);
        Assert.Equal(5, handler.Requetes.Count); // max 5 tentatives
    }

    [Fact]
    public async Task Un_5xx_est_reessaye_puis_reussit()
    {
        var handler = new FakeHttpHandler((_, i) => i == 0
            ? FakeHttpHandler.Json(HttpStatusCode.InternalServerError, """{"error":"boom"}""")
            : FakeHttpHandler.Json(HttpStatusCode.OK, """{"items":[]}"""));
        var client = TestHelpers.Firm(handler);

        var page = await client.ListCompaniesPageAsync(1, 20);

        Assert.Equal(2, handler.Requetes.Count);
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task Des_5xx_persistants_levent_apres_2_retries()
    {
        var handler = new FakeHttpHandler((_, _) =>
            FakeHttpHandler.Json(HttpStatusCode.ServiceUnavailable, """{"error":"indisponible"}"""));
        var client = TestHelpers.Firm(handler);

        var ex = await Assert.ThrowsAsync<PennyLaneApiException>(() => client.ListCompaniesPageAsync(1, 20));

        Assert.Equal(503, ex.StatusCode);
        Assert.Equal(3, handler.Requetes.Count); // 1 tentative + 2 retries
    }

    [Fact]
    public async Task Un_4xx_leve_immediatement_sans_retry_avec_le_corps()
    {
        var handler = new FakeHttpHandler((_, _) =>
            FakeHttpHandler.Json(HttpStatusCode.Forbidden, """{"error":"scope insuffisant"}"""));
        var client = TestHelpers.Firm(handler);

        var ex = await Assert.ThrowsAsync<PennyLaneApiException>(() => client.GetRawAsync(100195, "journals"));

        Assert.Equal(403, ex.StatusCode);
        Assert.False(ex.EstTropAncien);
        Assert.Contains("scope insuffisant", ex.Message);
        Assert.Single(handler.Requetes);
    }
}
