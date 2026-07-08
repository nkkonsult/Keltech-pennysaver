using Microsoft.Extensions.Configuration;
using Pennysaver.Data.Security;

namespace Pennysaver.Data.Tests;

public class MasterKeyTests
{
    private static IConfiguration Config(string? valeur)
    {
        var donnees = new Dictionary<string, string?>();
        if (valeur is not null)
        {
            donnees["PENNYSAVER_MASTER_KEY"] = valeur;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(donnees).Build();
    }

    private static void AssertMessageActionnable(InvalidOperationException ex)
    {
        Assert.Contains("PENNYSAVER_MASTER_KEY", ex.Message);
        Assert.Contains("openssl rand -base64 32", ex.Message);
    }

    [Fact]
    public void Cle_absente_leve_une_exception_francaise_actionnable()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => MasterKey.Lire(Config(null)));
        Assert.Contains("absente", ex.Message);
        AssertMessageActionnable(ex);
    }

    [Fact]
    public void Cle_vide_leve_une_exception_actionnable()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => MasterKey.Lire(Config("   ")));
        AssertMessageActionnable(ex);
    }

    [Fact]
    public void Base64_invalide_leve_une_exception_actionnable()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => MasterKey.Lire(Config("pas-du-base64-!!")));
        Assert.Contains("base64", ex.Message);
        AssertMessageActionnable(ex);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(48)]
    public void Longueur_differente_de_32_octets_leve_une_exception_actionnable(int longueur)
    {
        string base64 = Convert.ToBase64String(new byte[longueur]);
        var ex = Assert.Throws<InvalidOperationException>(() => MasterKey.Lire(Config(base64)));
        Assert.Contains("32 octets", ex.Message);
        AssertMessageActionnable(ex);
    }

    [Fact]
    public void Cle_valide_est_decodee_en_32_octets()
    {
        byte[] attendu = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        byte[] cle = MasterKey.Lire(Config(Convert.ToBase64String(attendu)));
        Assert.Equal(attendu, cle);
    }
}
