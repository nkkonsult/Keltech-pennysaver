using System.Text;
using Pennysaver.Core.Security;

namespace Pennysaver.Worker.Tests.Infra;

/// <summary>Protecteur factice réversible pour les tests (préfixe « fake: »). Aucune crypto réelle.</summary>
public sealed class FakeSecretProtector : ISecretProtector
{
    private const string Prefixe = "fake:";

    public byte[] Protect(string plaintext) => Encoding.UTF8.GetBytes(Prefixe + plaintext);

    public string Unprotect(ReadOnlySpan<byte> ciphertext)
    {
        var texte = Encoding.UTF8.GetString(ciphertext);
        return texte.StartsWith(Prefixe, StringComparison.Ordinal)
            ? texte[Prefixe.Length..]
            : throw new InvalidOperationException("Secret illisible (format inattendu).");
    }
}
