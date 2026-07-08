using System.Security.Cryptography;
using System.Text;
using Pennysaver.Core.Security;

namespace Pennysaver.Data.Security;

/// <summary>Chiffrement applicatif AES-256-GCM des secrets au repos.
/// Format binaire : [version:1 = 0x01][nonce:12][tag:16][ciphertext].
/// Nonce aléatoire à chaque chiffrement (deux Protect du même clair produisent des sorties différentes).
/// Toute altération (nonce, tag ou ciphertext) fait échouer Unprotect avec une exception cryptographique.</summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    private const byte Version = 0x01;
    private const int NonceSize = 12; // AesGcm.NonceByteSizes : 12 octets
    private const int TagSize = 16;   // AesGcm.TagByteSizes : 16 octets
    private const int HeaderSize = 1 + NonceSize + TagSize;
    private const int KeySize = 32;   // AES-256

    private readonly byte[] _key;

    /// <param name="key">Clé maître AES-256 : exactement 32 octets.</param>
    public AesGcmSecretProtector(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != KeySize)
        {
            throw new ArgumentException(
                $"La clé AES-256-GCM doit faire exactement {KeySize} octets (reçu : {key.Length}).", nameof(key));
        }

        _key = (byte[])key.Clone(); // copie défensive
    }

    public byte[] Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[] output = new byte[HeaderSize + plainBytes.Length];
        output[0] = Version;

        Span<byte> nonce = output.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        Span<byte> tag = output.AsSpan(1 + NonceSize, TagSize);
        Span<byte> cipher = output.AsSpan(HeaderSize);

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        return output;
    }

    public string Unprotect(ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < HeaderSize)
        {
            throw new CryptographicException(
                $"Secret chiffré invalide : données tronquées ({ciphertext.Length} octets, minimum attendu : {HeaderSize}).");
        }

        if (ciphertext[0] != Version)
        {
            throw new CryptographicException(
                $"Secret chiffré invalide : version {ciphertext[0]} non supportée (attendu : {Version}).");
        }

        ReadOnlySpan<byte> nonce = ciphertext.Slice(1, NonceSize);
        ReadOnlySpan<byte> tag = ciphertext.Slice(1 + NonceSize, TagSize);
        ReadOnlySpan<byte> cipher = ciphertext.Slice(HeaderSize);

        byte[] plainBytes = new byte[cipher.Length];
        using var aes = new AesGcm(_key, TagSize);
        // Lève AuthenticationTagMismatchException (CryptographicException) si la clé est mauvaise
        // ou si le moindre octet a été altéré.
        aes.Decrypt(nonce, cipher, tag, plainBytes);

        return Encoding.UTF8.GetString(plainBytes);
    }
}
