using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace Pennysaver.PennyLane.Tests;

/// <summary>GED (dms/files) et grand livre analytique (AGL) — formes prouvées le 09/07/2026 (docs/03 §9).</summary>
public class FirmV1ClientDmsAglTests
{
    // ---------- GED : mapping défensif complet d'un item ----------

    [Fact]
    public async Task Dms_mapping_complet_parent_folder_imbrique_dates_et_champs_absents()
    {
        const string json = """
        {
          "items": [
            {"id":481,"name":"FEC 2021.txt","path":"/Dossier annuel/Exercice 2021/FEC",
             "parent_folder":{"id":77},
             "url":"https://storage.example/rails/active_storage/x?sig=abc",
             "created_at":"2021-06-15T09:30:00Z","updated_at":"2021-06-16T10:00:00+02:00"},
            {"id":"482","name":null},
            {"id":483,"parent_folder":null,"created_at":"pas-une-date"}
          ],
          "has_more": true,
          "next_cursor": "curseur-suivant"
        }
        """;
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK, json));
        var client = TestHelpers.Firm(handler);

        var page = await client.GetDmsFilesPageAsync(100195, cursor: null, limit: 100);

        Assert.Equal(3, page.Items.Count);
        Assert.True(page.HasMore);
        Assert.Equal("curseur-suivant", page.NextCursor);

        // Item 1 : tout présent — parent_folder OBJET → ParentFolderId, dates tolérantes.
        var f1 = page.Items[0];
        Assert.Equal(481, f1.Id);
        Assert.Equal("FEC 2021.txt", f1.Name);
        Assert.Equal("/Dossier annuel/Exercice 2021/FEC", f1.Path);
        Assert.Equal(77, f1.ParentFolderId);
        Assert.Equal("https://storage.example/rails/active_storage/x?sig=abc", f1.Url);
        Assert.Equal(new DateTimeOffset(2021, 6, 15, 9, 30, 0, TimeSpan.Zero), f1.CreatedAt);
        Assert.Equal(new DateTimeOffset(2021, 6, 16, 10, 0, 0, TimeSpan.FromHours(2)), f1.UpdatedAt);

        // Item 2 : id STRING toléré, tout le reste absent/null.
        var f2 = page.Items[1];
        Assert.Equal(482, f2.Id);
        Assert.Null(f2.Name);
        Assert.Null(f2.Path);
        Assert.Null(f2.ParentFolderId);
        Assert.Null(f2.Url);
        Assert.Null(f2.CreatedAt);
        Assert.Null(f2.UpdatedAt);

        // Item 3 : parent_folder null explicite, date invalide → null (pas d'exception).
        var f3 = page.Items[2];
        Assert.Equal(483, f3.Id);
        Assert.Null(f3.ParentFolderId);
        Assert.Null(f3.CreatedAt);
    }

    // ---------- GED : pagination à curseur (cursor url-encodé) ----------

    [Fact]
    public async Task Dms_pagination_curseur_url_encode_puis_derniere_page()
    {
        var handler = new FakeHttpHandler((_, i) => i == 0
            ? FakeHttpHandler.Json(HttpStatusCode.OK,
                """{"items":[{"id":1}],"has_more":true,"next_cursor":"eyJpZCI6NDh9+/=fin"}""")
            : FakeHttpHandler.Json(HttpStatusCode.OK,
                """{"items":[{"id":2}],"has_more":false,"next_cursor":null}"""));
        var client = TestHelpers.Firm(handler);

        // Page 1 : pas de curseur → paramètre absent, limit transmis.
        var page1 = await client.GetDmsFilesPageAsync(100195, cursor: null, limit: 25);
        Assert.EndsWith("/companies/100195/dms/files", handler.Requetes[0].Uri.AbsolutePath);
        var query1 = TestHelpers.Query(handler.Requetes[0].Uri);
        Assert.Equal("25", query1["limit"]);
        Assert.False(query1.ContainsKey("cursor"));
        Assert.True(page1.HasMore);
        Assert.Equal("eyJpZCI6NDh9+/=fin", page1.NextCursor);

        // Page 2 : curseur repassé URL-ENCODÉ (les +, / et = du curseur ne cassent pas la query).
        var page2 = await client.GetDmsFilesPageAsync(100195, page1.NextCursor, limit: 25);
        Assert.Contains("cursor=eyJpZCI6NDh9%2B%2F%3Dfin", handler.Requetes[1].Uri.Query);
        var query2 = TestHelpers.Query(handler.Requetes[1].Uri);
        Assert.Equal("eyJpZCI6NDh9+/=fin", query2["cursor"]);
        Assert.Equal("25", query2["limit"]);

        Assert.False(page2.HasMore);
        Assert.Null(page2.NextCursor);
        Assert.Equal(2, page2.Items[0].Id);
    }

    // ---------- AGL : flux complet forme PLATE (constatée en réel) + corps STRICT ----------

    [Fact]
    public async Task Agl_flux_complet_forme_plate_create_poll_pending_puis_ready()
    {
        var handler = new FakeHttpHandler((_, i) => i switch
        {
            0 => FakeHttpHandler.Json(HttpStatusCode.Created, """{"id":91,"status":"pending"}"""),
            1 => FakeHttpHandler.Json(HttpStatusCode.OK, """{"id":91,"status":"pending"}"""),
            _ => FakeHttpHandler.Json(HttpStatusCode.OK,
                """{"id":91,"status":"ready","file_url":"https://files.example/agl.xlsx?sig=xyz"}"""),
        });
        var client = TestHelpers.Firm(handler);

        var creation = await client.CreateAglExportAsync(100195, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31));
        Assert.Equal(91, creation.Id);
        Assert.Equal("pending", creation.Status);
        Assert.Null(creation.FileUrl);

        var poll1 = await client.GetAglExportAsync(100195, 91);
        Assert.Equal("pending", poll1.Status);

        var poll2 = await client.GetAglExportAsync(100195, 91);
        Assert.Equal("ready", poll2.Status);
        Assert.Equal("https://files.example/agl.xlsx?sig=xyz", poll2.FileUrl);

        // Création : POST, bonne route, corps EXACTEMENT {period_start, period_end} — RIEN d'autre
        // (l'API rejette toute propriété inconnue en 400 ; "mode" ne doit PAS être envoyé).
        var creationReq = handler.Requetes[0];
        Assert.Equal(HttpMethod.Post, creationReq.Methode);
        Assert.EndsWith("/companies/100195/exports/analytical_general_ledgers", creationReq.Uri.AbsolutePath);
        Assert.Equal("Bearer token-de-test", creationReq.Autorisation);
        using var corps = JsonDocument.Parse(creationReq.Corps!);
        Assert.Equal(2, corps.RootElement.EnumerateObject().Count());
        Assert.Equal("2023-01-01", corps.RootElement.GetProperty("period_start").GetString());
        Assert.Equal("2023-12-31", corps.RootElement.GetProperty("period_end").GetString());

        // Poll : GET sur la route de l'export.
        Assert.Equal(HttpMethod.Get, handler.Requetes[1].Methode);
        Assert.EndsWith("/companies/100195/exports/analytical_general_ledgers/91", handler.Requetes[1].Uri.AbsolutePath);
    }

    // ---------- AGL : forme ENVELOPPÉE (tolérée par symétrie avec le FEC) ----------

    [Fact]
    public async Task Agl_flux_forme_enveloppee_analytical_general_ledger_export()
    {
        var handler = new FakeHttpHandler((_, i) => i switch
        {
            0 => FakeHttpHandler.Json(HttpStatusCode.Created,
                """{"analytical_general_ledger_export":{"id":12,"status":"pending"}}"""),
            _ => FakeHttpHandler.Json(HttpStatusCode.OK,
                """{"analytical_general_ledger_export":{"id":12,"status":"ready","file_url":"https://files.example/12.xlsx"}}"""),
        });
        var client = TestHelpers.Firm(handler);

        var creation = await client.CreateAglExportAsync(100195, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31));
        Assert.Equal(12, creation.Id);
        Assert.Equal("pending", creation.Status);

        var poll = await client.GetAglExportAsync(100195, 12);
        Assert.Equal(12, poll.Id);
        Assert.Equal("ready", poll.Status);
        Assert.Equal("https://files.example/12.xlsx", poll.FileUrl);
    }

    // ---------- Les nouvelles méthodes passent par le limiteur du token ----------

    [Fact]
    public async Task Les_nouvelles_methodes_acquierent_un_permis_du_limiteur_par_appel()
    {
        var handler = new FakeHttpHandler((r, _) => r.Method == HttpMethod.Post
            ? FakeHttpHandler.Json(HttpStatusCode.Created, """{"id":1,"status":"pending"}""")
            : FakeHttpHandler.Json(HttpStatusCode.OK, """{"items":[],"has_more":false,"id":1,"status":"pending"}"""));
        var limiteur = new LimiteurCompteur();
        var http = new HttpClient(handler);
        var client = new FirmV1Client(http, http, "token-de-test", limiteur, TestHelpers.Options());

        await client.GetDmsFilesPageAsync(100195, cursor: null);
        await client.CreateAglExportAsync(100195, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31));
        await client.GetAglExportAsync(100195, 1);

        // Un permis par appel API : même chemin (HttpRetryExecutor + limiteur du token) que le reste du client.
        Assert.Equal(3, limiteur.Acquisitions);
        Assert.Equal(3, handler.Requetes.Count);
    }

    /// <summary>Limiteur espion : compte les acquisitions, accorde toujours le permis.</summary>
    private sealed class LimiteurCompteur : RateLimiter
    {
        private int _acquisitions;

        public int Acquisitions => Volatile.Read(ref _acquisitions);

        public override TimeSpan? IdleDuration => null;

        public override RateLimiterStatistics? GetStatistics() => null;

        protected override RateLimitLease AttemptAcquireCore(int permitCount)
        {
            Interlocked.Increment(ref _acquisitions);
            return new BailAccorde();
        }

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _acquisitions);
            return ValueTask.FromResult<RateLimitLease>(new BailAccorde());
        }

        private sealed class BailAccorde : RateLimitLease
        {
            public override bool IsAcquired => true;
            public override IEnumerable<string> MetadataNames => [];
            public override bool TryGetMetadata(string metadataName, out object? metadata)
            {
                metadata = null;
                return false;
            }
        }
    }
}
