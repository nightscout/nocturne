using System.Security.Cryptography;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;

namespace Nocturne.Infrastructure.Shared.Services;

/// <summary>
/// AES-256-GCM sealing under a key derived from a configured secret. A sealed value is
/// <c>nonce || ciphertext || tag</c>.
/// </summary>
public static class AesGcmSecretBox
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 100_000;

    /// <summary>PBKDF2-SHA256 of <paramref name="secret"/>, sized for AES-256.</summary>
    public static byte[] DeriveKey(string secret, byte[] salt) =>
        KeyDerivation.Pbkdf2(
            password: secret,
            salt: salt,
            prf: KeyDerivationPrf.HMACSHA256,
            iterationCount: Iterations,
            numBytesRequested: KeySize);

    public static byte[] Seal(byte[] key, byte[] plaintext)
    {
        var sealedValue = new byte[NonceSize + plaintext.Length + TagSize];
        var nonce = sealedValue.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(
            nonce,
            plaintext,
            sealedValue.AsSpan(NonceSize, plaintext.Length),
            sealedValue.AsSpan(NonceSize + plaintext.Length, TagSize));

        return sealedValue;
    }

    /// <exception cref="ArgumentException"><paramref name="sealedValue"/> is too short to be sealed.</exception>
    /// <exception cref="CryptographicException">
    /// <paramref name="sealedValue"/> was not sealed with <paramref name="key"/>, or was altered.
    /// </exception>
    public static byte[] Open(byte[] key, byte[] sealedValue)
    {
        if (sealedValue.Length < NonceSize + TagSize)
        {
            throw new ArgumentException("Invalid ciphertext format");
        }

        var length = sealedValue.Length - NonceSize - TagSize;
        var plaintext = new byte[length];

        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(
            sealedValue.AsSpan(0, NonceSize),
            sealedValue.AsSpan(NonceSize, length),
            sealedValue.AsSpan(NonceSize + length, TagSize),
            plaintext);

        return plaintext;
    }
}
