using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Pennysaver.Core.Entities;
using Pennysaver.Data;
using Pennysaver.Data.Security;

namespace Pennysaver.Data.Tests;

/// <summary>Canari de cohérence de la clé maître (DatabaseInitializer.VerifierCoherenceCleMaitreAsync) :
/// une rotation/mauvaise PENNYSAVER_MASTER_KEY doit produire un log CRITICAL explicite,
/// sans exception propagée et sans jamais logger le clair.</summary>
public sealed class CanariCleMaitreTests : IDisposable
{
    private readonly SqliteInMemoryDb _db = new();
    private readonly LoggerEspion _logger = new();

    private static AesGcmSecretProtector Protector(byte remplissage)
    {
        var cle = new byte[32];
        Array.Fill(cle, remplissage);
        return new AesGcmSecretProtector(cle);
    }

    [Fact]
    public async Task BaseVide_RetourneTrue_SansLogCritical()
    {
        await using var ctx = _db.CreateContext();

        bool ok = await DatabaseInitializer.VerifierCoherenceCleMaitreAsync(ctx, Protector(0x11), _logger);

        Assert.True(ok);
        Assert.Empty(_logger.EntreesCritical);
    }

    [Fact]
    public async Task SecretChiffreAvecLaBonneCle_RetourneTrue_SansLogCritical()
    {
        var protector = Protector(0x11);
        await SeedCabinetAsync(protector.Protect("token-pennylane-secret"));

        await using var ctx = _db.CreateContext();
        bool ok = await DatabaseInitializer.VerifierCoherenceCleMaitreAsync(ctx, protector, _logger);

        Assert.True(ok);
        Assert.Empty(_logger.EntreesCritical);
    }

    [Fact]
    public async Task SecretChiffreAvecUneAutreCle_RetourneFalse_SansException_AvecLogCriticalExplicite()
    {
        const string clair = "token-pennylane-secret";
        var ancienneCle = Protector(0x11);
        var nouvelleCle = Protector(0x22); // rotation : clé différente de celle qui a chiffré
        await SeedCabinetAsync(ancienneCle.Protect(clair));

        await using var ctx = _db.CreateContext();
        // Ne doit PAS propager AuthenticationTagMismatchException / CryptographicException.
        bool ok = await DatabaseInitializer.VerifierCoherenceCleMaitreAsync(ctx, nouvelleCle, _logger);

        Assert.False(ok);
        string message = Assert.Single(_logger.EntreesCritical);
        Assert.Contains("PENNYSAVER_MASTER_KEY", message);
        Assert.Contains("rotation", message);
        // Le clair ne doit JAMAIS apparaître dans les logs.
        Assert.All(_logger.ToutesEntrees, m => Assert.DoesNotContain(clair, m));
    }

    [Fact]
    public async Task SansCabinet_LeCanariRetombeSurS3Config_MauvaiseCle_RetourneFalse()
    {
        var ancienneCle = Protector(0x11);
        var nouvelleCle = Protector(0x22);
        await SeedS3ConfigAsync(ancienneCle.Protect("AKIA-access-key"));

        await using var ctx = _db.CreateContext();
        bool ok = await DatabaseInitializer.VerifierCoherenceCleMaitreAsync(ctx, nouvelleCle, _logger);

        Assert.False(ok);
        Assert.Single(_logger.EntreesCritical);
    }

    [Fact]
    public async Task SecretTronqueEnBase_RetourneFalse_SansException()
    {
        // Corruption (données tronquées) : Unprotect lève CryptographicException dès la validation
        // du format ; le canari doit l'absorber de la même façon qu'une mauvaise clé.
        await SeedCabinetAsync([0x01, 0x02, 0x03]);

        await using var ctx = _db.CreateContext();
        bool ok = await DatabaseInitializer.VerifierCoherenceCleMaitreAsync(ctx, Protector(0x11), _logger);

        Assert.False(ok);
        Assert.Single(_logger.EntreesCritical);
    }

    private async Task SeedCabinetAsync(byte[] tokenChiffre)
    {
        await using var ctx = _db.CreateContext();
        var client = new Client { Nom = "AVEIA" };
        ctx.Clients.Add(client);
        ctx.Cabinets.Add(new Cabinet { ClientId = client.Id, Nom = "Cabinet test", TokenChiffre = tokenChiffre });
        await ctx.SaveChangesAsync();
    }

    private async Task SeedS3ConfigAsync(byte[] accessKeyChiffre)
    {
        await using var ctx = _db.CreateContext();
        var client = new Client { Nom = "AVEIA" };
        ctx.Clients.Add(client);
        ctx.S3Configs.Add(new S3Config
        {
            ClientId = client.Id,
            Endpoint = "https://s3.example",
            Region = "fr-par",
            Bucket = "pennysaver-test",
            AccessKeyChiffre = accessKeyChiffre,
            SecretChiffre = [0x01],
        });
        await ctx.SaveChangesAsync();
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Logger de test : capture les messages formatés par niveau.</summary>
    private sealed class LoggerEspion : ILogger
    {
        private readonly List<(LogLevel Niveau, string Message)> _entrees = [];

        public IReadOnlyList<string> EntreesCritical =>
            _entrees.Where(e => e.Niveau == LogLevel.Critical).Select(e => e.Message).ToList();

        public IReadOnlyList<string> ToutesEntrees => _entrees.Select(e => e.Message).ToList();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => _entrees.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
    }
}
