using System.Net;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Pennysaver.PennyLane.Tests;

public class RateLimiterTests
{
    [Fact]
    public void Meme_token_meme_limiteur_tokens_differents_limiteurs_independants()
    {
        using var registre = new TokenRateLimiterRegistry();

        var a1 = registre.GetLimiter("token-a");
        var a2 = registre.GetLimiter("token-a");
        var b = registre.GetLimiter("token-b");

        Assert.Same(a1, a2);
        Assert.NotSame(a1, b);
    }

    [Fact]
    public async Task Le_limiteur_par_defaut_retarde_la_26e_requete()
    {
        using var registre = new TokenRateLimiterRegistry();
        var limiteur = registre.GetLimiter("token-quota");

        // Les 25 premiers permis (25 req / 5 s) s'obtiennent immédiatement.
        var baux = new List<RateLimitLease>();
        for (var i = 0; i < 25; i++)
        {
            var bail = await limiteur.AcquireAsync(1, CancellationToken.None);
            Assert.True(bail.IsAcquired, $"Le permis n°{i + 1} aurait dû être immédiat.");
            baux.Add(bail);
        }

        // Le 26e est mis en file (fenêtre de 5 s non réapprovisionnée) : pas complété tout de suite.
        using var cts = new CancellationTokenSource();
        var tache26 = limiteur.AcquireAsync(1, cts.Token).AsTask();
        await Task.Delay(200);
        Assert.False(tache26.IsCompleted, "La 26e requête aurait dû être retardée.");

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tache26);
        foreach (var bail in baux)
        {
            bail.Dispose();
        }
    }

    [Fact]
    public async Task Un_petit_limiteur_injecte_retarde_puis_libere_la_requete_suivante()
    {
        // Fabrique injectée : 2 permis / 250 ms — prouve le comportement fenêtre glissante vite.
        using var registre = new TokenRateLimiterRegistry(() => new SlidingWindowRateLimiter(
            new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 2,
                Window = TimeSpan.FromMilliseconds(250),
                SegmentsPerWindow = 1,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 100,
                AutoReplenishment = true,
            }));
        var limiteur = registre.GetLimiter("token-mini");

        (await limiteur.AcquireAsync(1, CancellationToken.None)).Dispose();
        (await limiteur.AcquireAsync(1, CancellationToken.None)).Dispose();

        var tache3 = limiteur.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.False(tache3.IsCompleted, "La 3e requête aurait dû attendre la fenêtre.");

        // Après réapprovisionnement de la fenêtre, la requête en file aboutit.
        using var bail3 = await tache3.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(bail3.IsAcquired);
    }

    [Fact]
    public void La_factory_demande_le_limiteur_du_token_pour_firm_et_v2()
    {
        var registre = Substitute.For<ITokenRateLimiterRegistry>();
        using var limiteur = TestHelpers.Limiteur();
        registre.GetLimiter(Arg.Any<string>()).Returns(limiteur);

        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>()).Returns(_ =>
            new HttpClient(new FakeHttpHandler((_, _) => FakeHttpHandler.Json(HttpStatusCode.OK, "{}"))));

        var factory = new PennyLaneClientFactory(httpFactory, registre, Options.Create(new PennyLaneOptions()));

        var firm = factory.CreateFirmV1("token-partage");
        var v2 = factory.CreateV2("token-partage");

        Assert.NotNull(firm);
        Assert.NotNull(v2);
        // Firm v1 ET Company v2 créés avec le même token → le registre est sollicité pour CE token
        // les deux fois (même limiteur partagé, quota commun 25 req / 5 s).
        registre.Received(2).GetLimiter("token-partage");
        httpFactory.Received(1).CreateClient(PennyLaneHttpClientNames.Download);
        httpFactory.Received(2).CreateClient(PennyLaneHttpClientNames.Api);
    }
}
