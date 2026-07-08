namespace Pennysaver.Core.Security;

/// <summary>Chiffrement applicatif des secrets au repos (tokens PennyLane, credentials S3).
/// Implémentation : AES-256-GCM, format binaire [version:1][nonce:12][tag:16][ciphertext],
/// clé maître lue depuis la variable d'environnement PENNYSAVER_MASTER_KEY (base64, 32 octets) —
/// jamais en base, jamais commitée.</summary>
public interface ISecretProtector
{
    byte[] Protect(string plaintext);
    string Unprotect(ReadOnlySpan<byte> ciphertext);
}
