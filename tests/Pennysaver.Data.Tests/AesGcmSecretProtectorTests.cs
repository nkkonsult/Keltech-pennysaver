using System.Security.Cryptography;
using Pennysaver.Data.Security;

namespace Pennysaver.Data.Tests;

public class AesGcmSecretProtectorTests
{
    private static byte[] CleAleatoire() => RandomNumberGenerator.GetBytes(32);

    private readonly AesGcmSecretProtector _protector = new(CleAleatoire());

    [Theory]
    [InlineData("token-secret-test")]
    [InlineData("")]
    [InlineData("éàçüœ — accents & 漢字 🚀 fin")]
    [InlineData("ligne1\nligne2\ttab")]
    public void Roundtrip_restitue_le_clair(string clair)
    {
        byte[] chiffre = _protector.Protect(clair);
        string dechiffre = _protector.Unprotect(chiffre);
        Assert.Equal(clair, dechiffre);
    }

    [Fact]
    public void Format_binaire_version_nonce_tag_ciphertext()
    {
        byte[] chiffre = _protector.Protect("abc");
        // [version:1][nonce:12][tag:16][ciphertext:3 octets utf-8]
        Assert.Equal(1 + 12 + 16 + 3, chiffre.Length);
        Assert.Equal(0x01, chiffre[0]);
    }

    [Fact]
    public void Deux_Protect_du_meme_clair_donnent_des_sorties_differentes()
    {
        byte[] a = _protector.Protect("même clair");
        byte[] b = _protector.Protect("même clair");
        Assert.False(a.SequenceEqual(b));
        // Et plus précisément : les nonces diffèrent.
        Assert.False(a.AsSpan(1, 12).SequenceEqual(b.AsSpan(1, 12)));
    }

    [Theory]
    [InlineData(5)]   // octet du nonce
    [InlineData(20)]  // octet du tag
    public void Alteration_d_un_octet_de_l_entete_leve_une_exception_cryptographique(int index)
    {
        byte[] chiffre = _protector.Protect("secret à protéger");
        chiffre[index] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => _protector.Unprotect(chiffre));
    }

    [Fact]
    public void Alteration_d_un_octet_du_ciphertext_leve_une_exception_cryptographique()
    {
        byte[] chiffre = _protector.Protect("secret à protéger");
        chiffre[^1] ^= 0x01; // dernier octet = ciphertext
        Assert.ThrowsAny<CryptographicException>(() => _protector.Unprotect(chiffre));
    }

    [Fact]
    public void Mauvaise_cle_leve_une_exception_cryptographique()
    {
        byte[] chiffre = _protector.Protect("secret");
        var autreProtector = new AesGcmSecretProtector(CleAleatoire());
        Assert.ThrowsAny<CryptographicException>(() => autreProtector.Unprotect(chiffre));
    }

    [Fact]
    public void Ciphertext_tronque_leve_une_exception_claire()
    {
        byte[] chiffre = _protector.Protect("secret");
        var ex = Assert.ThrowsAny<CryptographicException>(() => _protector.Unprotect(chiffre.AsSpan(0, 10)));
        Assert.Contains("tronqué", ex.Message);
    }

    [Fact]
    public void Version_inconnue_leve_une_exception_claire()
    {
        byte[] chiffre = _protector.Protect("secret");
        chiffre[0] = 0x02;
        var ex = Assert.ThrowsAny<CryptographicException>(() => _protector.Unprotect(chiffre));
        Assert.Contains("version", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(0)]
    public void Cle_de_mauvaise_longueur_rejetee_a_la_construction(int longueur)
    {
        Assert.Throws<ArgumentException>(() => new AesGcmSecretProtector(new byte[longueur]));
    }
}
