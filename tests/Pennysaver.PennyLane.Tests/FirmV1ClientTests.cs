using System.Net;
using System.Text.Json;

namespace Pennysaver.PennyLane.Tests;

public class FirmV1ClientTests
{
    // ---------- Flux FEC : forme PLATE ----------

    [Fact]
    public async Task Fec_flux_complet_forme_plate_create_poll_pending_puis_ready()
    {
        var handler = new FakeHttpHandler((_, i) => i switch
        {
            0 => FakeHttpHandler.Json(HttpStatusCode.Created, """{"id":42,"status":"pending"}"""),
            1 => FakeHttpHandler.Json(HttpStatusCode.OK, """{"id":42,"status":"pending"}"""),
            _ => FakeHttpHandler.Json(HttpStatusCode.OK,
                """{"id":42,"status":"ready","file_url":"https://files.example/fec.txt?sig=abc"}"""),
        });
        var client = TestHelpers.Firm(handler);

        var creation = await client.CreateFecExportAsync(100195, new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31));
        Assert.Equal(42, creation.Id);
        Assert.Equal("pending", creation.Status);
        Assert.Null(creation.FileUrl);

        var poll1 = await client.GetFecExportAsync(100195, 42);
        Assert.Equal("pending", poll1.Status);
        Assert.Null(poll1.FileUrl);

        var poll2 = await client.GetFecExportAsync(100195, 42);
        Assert.Equal("ready", poll2.Status);
        Assert.Equal("https://files.example/fec.txt?sig=abc", poll2.FileUrl);

        // Requête de création : POST, bonne route, corps EXACTEMENT {period_start, period_end}.
        var creationReq = handler.Requetes[0];
        Assert.Equal(HttpMethod.Post, creationReq.Methode);
        Assert.EndsWith("/companies/100195/exports/fecs", creationReq.Uri.AbsolutePath);
        Assert.Equal("Bearer token-de-test", creationReq.Autorisation);
        using var corps = JsonDocument.Parse(creationReq.Corps!);
        Assert.Equal(2, corps.RootElement.EnumerateObject().Count());
        Assert.Equal("2023-01-01", corps.RootElement.GetProperty("period_start").GetString());
        Assert.Equal("2023-12-31", corps.RootElement.GetProperty("period_end").GetString());

        // Poll : GET sur la route de l'export.
        Assert.Equal(HttpMethod.Get, handler.Requetes[1].Methode);
        Assert.EndsWith("/companies/100195/exports/fecs/42", handler.Requetes[1].Uri.AbsolutePath);
    }

    // ---------- Flux FEC : forme ENVELOPPÉE "fec_export" ----------

    [Fact]
    public async Task Fec_flux_complet_forme_enveloppee_fec_export()
    {
        var handler = new FakeHttpHandler((_, i) => i switch
        {
            0 => FakeHttpHandler.Json(HttpStatusCode.Created, """{"fec_export":{"id":7,"status":"pending"}}"""),
            _ => FakeHttpHandler.Json(HttpStatusCode.OK,
                """{"fec_export":{"id":7,"status":"ready","file_url":"https://files.example/7.txt"}}"""),
        });
        var client = TestHelpers.Firm(handler);

        var creation = await client.CreateFecExportAsync(100195, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31));
        Assert.Equal(7, creation.Id);
        Assert.Equal("pending", creation.Status);

        var poll = await client.GetFecExportAsync(100195, 7);
        Assert.Equal(7, poll.Id);
        Assert.Equal("ready", poll.Status);
        Assert.Equal("https://files.example/7.txt", poll.FileUrl);
    }

    // ---------- ledger_entries : mapping défensif complet ----------

    [Fact]
    public async Task LedgerEntries_mapping_journal_objet_et_string_attachment_present_absent_date_nulle()
    {
        const string json = """
        {
          "items": [
            {"id":1,"date":"2023-05-04","label":"Achat fournitures","invoice_number":"F123",
             "piece_number":"AC-11","journal":{"code":"AC","label":"Achats"},
             "attachment":{"filename":"facture.pdf","url":"https://files.example/facture.pdf"}},
            {"id":2,"date":"2023-05-05T10:30:00Z","label":null,"invoice_number":null,
             "piece_number":"BQ-2","journal":"BQ","attachment":null},
            {"id":3,"date":null,"piece_number":null}
          ],
          "total_items": 3, "current_page": 1, "total_pages": 1
        }
        """;
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK, json));
        var client = TestHelpers.Firm(handler);

        var page = await client.GetLedgerEntriesPageAsync(100195, 1, 100);

        Assert.EndsWith("/companies/100195/ledger_entries", handler.Requetes[0].Uri.AbsolutePath);
        var query = TestHelpers.Query(handler.Requetes[0].Uri);
        Assert.Equal("1", query["page"]);
        Assert.Equal("100", query["per_page"]);

        Assert.Equal(3, page.Items.Count);
        Assert.Equal(3, page.TotalItems);
        Assert.Equal(1, page.CurrentPage);
        Assert.Equal(1, page.TotalPages);

        // Item 1 : journal OBJET → code ; attachment présent ; date simple.
        var e1 = page.Items[0];
        Assert.Equal(1, e1.Id);
        Assert.Equal(new DateOnly(2023, 5, 4), e1.Date);
        Assert.Equal("Achat fournitures", e1.Label);
        Assert.Equal("F123", e1.InvoiceNumber);
        Assert.Equal("AC-11", e1.PieceNumber);
        Assert.Equal("AC", e1.Journal);
        Assert.NotNull(e1.Attachment);
        Assert.Equal("facture.pdf", e1.Attachment.Filename);
        Assert.Equal("https://files.example/facture.pdf", e1.Attachment.Url);

        // Item 2 : journal STRING ; attachment null explicite ; date-heure tolérée.
        var e2 = page.Items[1];
        Assert.Equal(2, e2.Id);
        Assert.Equal(new DateOnly(2023, 5, 5), e2.Date);
        Assert.Null(e2.Label);
        Assert.Null(e2.InvoiceNumber);
        Assert.Equal("BQ-2", e2.PieceNumber);
        Assert.Equal("BQ", e2.Journal);
        Assert.Null(e2.Attachment);

        // Item 3 : date nulle, journal manquant, attachment manquant.
        var e3 = page.Items[2];
        Assert.Equal(3, e3.Id);
        Assert.Null(e3.Date);
        Assert.Null(e3.Journal);
        Assert.Null(e3.Attachment);
        Assert.Null(e3.PieceNumber);
    }

    // ---------- fiscal_years : les 3 formes de réponse ----------

    [Fact]
    public async Task FiscalYears_parse_tableau_nu_items_et_fiscal_years()
    {
        const string exercice = """{"id":9,"start":"2023-01-01","finish":"2023-12-31","status":"closed"}""";
        var handler = new FakeHttpHandler((_, i) => i switch
        {
            0 => FakeHttpHandler.Json(HttpStatusCode.OK, $"[{exercice}]"),
            1 => FakeHttpHandler.Json(HttpStatusCode.OK, $$"""{"items":[{{exercice}}]}"""),
            _ => FakeHttpHandler.Json(HttpStatusCode.OK, $$"""{"fiscal_years":[{{exercice}}]}"""),
        });
        var client = TestHelpers.Firm(handler);

        for (var forme = 0; forme < 3; forme++)
        {
            var exercices = await client.GetFiscalYearsAsync(100195);
            Assert.Single(exercices);
            Assert.Equal(9, exercices[0].Id);
            Assert.Equal(new DateOnly(2023, 1, 1), exercices[0].Start);
            Assert.Equal(new DateOnly(2023, 12, 31), exercices[0].Finish);
            Assert.Equal("closed", exercices[0].Status);
        }

        Assert.All(handler.Requetes, r => Assert.EndsWith("/companies/100195/fiscal_years", r.Uri.AbsolutePath));
    }

    // ---------- companies : pagination offset ----------

    [Fact]
    public async Task ListCompanies_mappe_la_page_offset()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK,
            """{"items":[{"id":100195,"name":"Dossier démo"}],"total_items":1485,"current_page":2,"total_pages":75}"""));
        var client = TestHelpers.Firm(handler);

        var page = await client.ListCompaniesPageAsync(2, 20);

        Assert.EndsWith("/companies", handler.Requetes[0].Uri.AbsolutePath);
        var query = TestHelpers.Query(handler.Requetes[0].Uri);
        Assert.Equal("2", query["page"]);
        Assert.Equal("20", query["per_page"]);

        Assert.Single(page.Items);
        Assert.Equal(100195, page.Items[0].Id);
        Assert.Equal("Dossier démo", page.Items[0].Name);
        Assert.Equal(1485, page.TotalItems);
        Assert.Equal(2, page.CurrentPage);
        Assert.Equal(75, page.TotalPages);
    }

    // ---------- GetRawAsync : document brut ----------

    [Fact]
    public async Task GetRaw_retourne_le_document_brut_sur_la_bonne_route()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK,
            """{"items":[{"id":1,"code":"AC","label":"Achats"}]}"""));
        var client = TestHelpers.Firm(handler);

        using var doc = await client.GetRawAsync(100195, "journals");

        Assert.EndsWith("/companies/100195/journals", handler.Requetes[0].Uri.AbsolutePath);
        Assert.Equal("AC", doc.RootElement.GetProperty("items")[0].GetProperty("code").GetString());
    }

    // ---------- DownloadAsync : SANS Authorization ----------

    [Fact]
    public async Task Download_n_envoie_pas_le_header_Authorization()
    {
        var handler = new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("JournalCode\tJournalLib\tEcritureNum"),
        });
        var client = TestHelpers.Firm(handler);

        await using var flux = await client.DownloadAsync("https://files.example/presigned?X-Amz-Signature=xyz");
        using var lecteur = new StreamReader(flux);
        var contenu = await lecteur.ReadToEndAsync();

        Assert.StartsWith("JournalCode", contenu);
        Assert.Null(handler.Requetes[0].Autorisation);
        Assert.Equal("https://files.example/presigned?X-Amz-Signature=xyz", handler.Requetes[0].Uri.ToString());
    }

    [Fact]
    public async Task Download_gere_un_429_avec_retry_after_puis_reussit()
    {
        var handler = new FakeHttpHandler((_, i) => i == 0
            ? FakeHttpHandler.Json(HttpStatusCode.TooManyRequests, "{}", ("Retry-After", "0"))
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("%PDF-1.4") });
        var client = TestHelpers.Firm(handler);

        await using var flux = await client.DownloadAsync("https://files.example/piece.pdf");
        using var lecteur = new StreamReader(flux);

        Assert.StartsWith("%PDF", await lecteur.ReadToEndAsync());
        Assert.Equal(2, handler.Requetes.Count);
        Assert.All(handler.Requetes, r => Assert.Null(r.Autorisation));
    }

    // ---------- En-têtes API ----------

    [Fact]
    public async Task Les_appels_api_envoient_Bearer_et_Accept_json()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK, """{"items":[]}"""));
        var client = TestHelpers.Firm(handler);

        await client.ListCompaniesPageAsync(1, 20);

        Assert.Equal("Bearer token-de-test", handler.Requetes[0].Autorisation);
        Assert.Contains("application/json", handler.Requetes[0].Accept);
    }
}
