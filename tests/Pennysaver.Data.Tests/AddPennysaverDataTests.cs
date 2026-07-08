using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pennysaver.Core.Security;

namespace Pennysaver.Data.Tests;

public class AddPennysaverDataTests
{
    private static IConfiguration Config(Dictionary<string, string?> valeurs) =>
        new ConfigurationBuilder().AddInMemoryCollection(valeurs).Build();

    private static Dictionary<string, string?> ConfigSqlite() => new()
    {
        ["Database:Provider"] = "sqlite",
        ["ConnectionStrings:Db"] = "DataSource=:memory:",
        ["PENNYSAVER_MASTER_KEY"] = Convert.ToBase64String(new byte[32]),
    };

    [Fact]
    public void Enregistre_factory_contexte_scoped_protecteur_et_initialiseur()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // toujours présent dans un hôte réel
        services.AddPennysaverData(Config(ConfigSqlite()));

        using var provider = services.BuildServiceProvider();

        // Factory (singleton) ET contexte scoped — requis par Blazor Server et le Worker.
        var factory = provider.GetRequiredService<IDbContextFactory<PennysaverDbContext>>();
        using (var ctx = factory.CreateDbContext())
        {
            Assert.True(ctx.Database.IsSqlite());
        }

        using (var scope = provider.CreateScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<PennysaverDbContext>();
            Assert.True(ctx.Database.IsSqlite());
        }

        // ISecretProtector singleton et fonctionnel.
        var protecteur = provider.GetRequiredService<ISecretProtector>();
        Assert.Same(protecteur, provider.GetRequiredService<ISecretProtector>());
        Assert.Equal("abc", protecteur.Unprotect(protecteur.Protect("abc")));

        // HostedService d'initialisation enregistré.
        Assert.Contains(provider.GetServices<IHostedService>(), s => s is DatabaseInitializer);
    }

    [Fact]
    public void Provider_postgres_par_defaut()
    {
        var config = ConfigSqlite();
        config.Remove("Database:Provider");
        config["ConnectionStrings:Db"] = "Host=localhost;Database=x;Username=u;Password=p";

        var services = new ServiceCollection();
        services.AddPennysaverData(Config(config));
        using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IDbContextFactory<PennysaverDbContext>>();
        using var ctx = factory.CreateDbContext();
        Assert.True(ctx.Database.IsNpgsql());
    }

    [Fact]
    public void Provider_inconnu_leve_une_exception_claire()
    {
        var config = ConfigSqlite();
        config["Database:Provider"] = "oracle";

        var services = new ServiceCollection();
        services.AddPennysaverData(Config(config));
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IDbContextFactory<PennysaverDbContext>>().CreateDbContext());
        Assert.Contains("oracle", ex.Message);
        Assert.Contains("postgres", ex.Message);
    }

    [Fact]
    public void Chaine_de_connexion_absente_leve_une_exception_claire()
    {
        var config = ConfigSqlite();
        config.Remove("ConnectionStrings:Db");

        var services = new ServiceCollection();
        services.AddPennysaverData(Config(config));
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IDbContextFactory<PennysaverDbContext>>().CreateDbContext());
        Assert.Contains("ConnectionStrings", ex.Message);
    }

    [Fact]
    public async Task Initialiseur_sqlite_cree_le_schema_au_demarrage()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"pennysaver-test-{Guid.NewGuid():N}.db");
        try
        {
            var config = ConfigSqlite();
            config["ConnectionStrings:Db"] = $"DataSource={dbPath}";

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddPennysaverData(Config(config));
            using var provider = services.BuildServiceProvider();

            var initialiseur = provider.GetServices<IHostedService>().OfType<DatabaseInitializer>().Single();
            await initialiseur.StartAsync(CancellationToken.None);
            await initialiseur.StopAsync(CancellationToken.None);

            var factory = provider.GetRequiredService<IDbContextFactory<PennysaverDbContext>>();
            await using var ctx = await factory.CreateDbContextAsync();
            Assert.Empty(ctx.Clients); // la table existe → la requête réussit
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
    }

    [Fact]
    public void Cle_maitre_absente_fait_echouer_la_resolution_du_protecteur()
    {
        var config = ConfigSqlite();
        config.Remove("PENNYSAVER_MASTER_KEY");

        var services = new ServiceCollection();
        services.AddPennysaverData(Config(config));
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ISecretProtector>());
        Assert.Contains("PENNYSAVER_MASTER_KEY", ex.Message);
        Assert.Contains("openssl rand -base64 32", ex.Message);
    }
}
