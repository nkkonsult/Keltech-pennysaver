using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane.Tests;

public class DependencyInjectionTests
{
    [Fact]
    public async Task AddPennysaverPennyLane_cable_la_factory_de_bout_en_bout()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK,
            """{"items":[{"id":100195,"name":"Dossier démo"}],"total_items":1,"current_page":1,"total_pages":1}"""));

        var services = new ServiceCollection();
        services.AddPennysaverPennyLane();
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler));

        await using var fournisseur = services.BuildServiceProvider();
        var factory = fournisseur.GetRequiredService<IPennyLaneClientFactory>();
        var client = factory.CreateFirmV1("token-di");

        var page = await client.ListCompaniesPageAsync(1, 20);

        var item = Assert.Single(page.Items);
        Assert.Equal(100195, item.Id);
        // URL réelle par défaut (surchargeable via PennyLaneOptions).
        Assert.StartsWith("https://app.pennylane.com/api/external/firm/v1/companies", handler.Requetes[0].Uri.ToString());
        Assert.Equal("Bearer token-di", handler.Requetes[0].Autorisation);
    }

    [Fact]
    public async Task Les_options_permettent_de_surcharger_les_urls_de_base()
    {
        var handler = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK,
            """{"items":[],"has_more":false,"next_cursor":null}"""));

        var services = new ServiceCollection();
        services.AddPennysaverPennyLane(options =>
        {
            options.FirmBaseUrl = "https://exemple.test/firm/v1";
            options.V2BaseUrl = "https://exemple.test/v2";
        });
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler));

        await using var fournisseur = services.BuildServiceProvider();
        var factory = fournisseur.GetRequiredService<IPennyLaneClientFactory>();

        await factory.CreateV2("token-di").GetChangelogPageAsync(9, "customers", null, null);

        Assert.StartsWith("https://exemple.test/v2/changelogs/customers", handler.Requetes[0].Uri.ToString());
    }

    [Fact]
    public async Task Le_registre_de_limiteurs_est_un_singleton_et_l_inscription_est_composable()
    {
        var services = new ServiceCollection();
        services.AddPennysaverPennyLane();
        services.AddPennysaverPennyLane(); // double appel : TryAdd → pas de doublon, pas d'écrasement

        await using var fournisseur = services.BuildServiceProvider();

        var registre1 = fournisseur.GetRequiredService<ITokenRateLimiterRegistry>();
        var registre2 = fournisseur.GetRequiredService<ITokenRateLimiterRegistry>();
        Assert.Same(registre1, registre2);

        var factory1 = fournisseur.GetRequiredService<IPennyLaneClientFactory>();
        var factory2 = fournisseur.GetRequiredService<IPennyLaneClientFactory>();
        Assert.Same(factory1, factory2);

        Assert.Single(fournisseur.GetServices<ITokenRateLimiterRegistry>());
        Assert.Single(fournisseur.GetServices<IPennyLaneClientFactory>());
    }
}
