using System.Security.Cryptography;
using System.Text;
using Pennysaver.Core.Entities;
using Pennysaver.Data.Security;

namespace Pennysaver.Data.Tests;

/// <summary>Preuve « aucun secret en clair en base » : le token chiffré est sauvegardé via le
/// DbContext, puis la colonne est relue en SQL bas niveau et on affirme que les octets du clair
/// n'y figurent pas.</summary>
public class ChiffrementAuReposTests : IDisposable
{
    private readonly SqliteInMemoryDb _db = new();
    private readonly AesGcmSecretProtector _protector = new(RandomNumberGenerator.GetBytes(32));

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Le_token_en_base_ne_contient_pas_le_clair_et_le_roundtrip_fonctionne()
    {
        const string clair = "token-secret-test";

        using (var ctx = _db.CreateContext())
        {
            var client = new Client { Nom = "Client A" };
            var cabinet = new Cabinet
            {
                ClientId = client.Id,
                Nom = "Cabinet A",
                TokenChiffre = _protector.Protect(clair),
            };
            ctx.Clients.Add(client);
            ctx.Cabinets.Add(cabinet);
            ctx.SaveChanges();
        }

        // Lecture BRUTE de la colonne, sans passer par EF.
        byte[] colonneBrute;
        using (var cmd = _db.Connection.CreateCommand())
        {
            cmd.CommandText = "SELECT TokenChiffre FROM Cabinets";
            colonneBrute = (byte[])cmd.ExecuteScalar()!;
        }

        byte[] octetsClair = Encoding.UTF8.GetBytes(clair);
        Assert.True(colonneBrute.Length >= 1 + 12 + 16, "La colonne doit contenir l'enveloppe AES-GCM complète.");
        Assert.True(colonneBrute.AsSpan().IndexOf(octetsClair) < 0,
            "Les octets du clair ne doivent JAMAIS figurer dans la colonne persistée.");
        // Le clair ne doit pas non plus apparaître dans une interprétation texte du blob.
        Assert.DoesNotContain(clair, Encoding.Latin1.GetString(colonneBrute));

        // Roundtrip : ce qui a été relu de la base se déchiffre bien.
        Assert.Equal(clair, _protector.Unprotect(colonneBrute));
    }
}
