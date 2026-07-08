using Microsoft.Extensions.Configuration;

namespace Pennysaver.Data.Security;

/// <summary>Lecture et validation de la clé maître de chiffrement des secrets.
/// Lue via IConfiguration["PENNYSAVER_MASTER_KEY"] (couvre la variable d'environnement du même nom).
/// Attendu : base64 de 32 octets exactement.</summary>
public static class MasterKey
{
    public const string NomVariable = "PENNYSAVER_MASTER_KEY";

    private const string AideGeneration =
        "Générez une clé valide avec : openssl rand -base64 32, puis définissez la variable " +
        "d'environnement PENNYSAVER_MASTER_KEY avec cette valeur (base64 de 32 octets).";

    /// <summary>Lit et valide la clé maître. Lève une <see cref="InvalidOperationException"/>
    /// avec un message français actionnable si elle est absente ou invalide.</summary>
    public static byte[] Lire(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        string? valeur = configuration[NomVariable];
        if (string.IsNullOrWhiteSpace(valeur))
        {
            throw new InvalidOperationException(
                $"La clé maître {NomVariable} est absente : impossible de chiffrer/déchiffrer les secrets. {AideGeneration}");
        }

        byte[] cle;
        try
        {
            cle = Convert.FromBase64String(valeur);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException(
                $"La clé maître {NomVariable} n'est pas un base64 valide. {AideGeneration}");
        }

        if (cle.Length != 32)
        {
            throw new InvalidOperationException(
                $"La clé maître {NomVariable} doit faire 32 octets une fois décodée (reçu : {cle.Length} octets). {AideGeneration}");
        }

        return cle;
    }
}
