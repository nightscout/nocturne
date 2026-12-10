using System.Text.Json;

namespace Nocturne.API.Services.Platform.InstanceKey;

/// <summary>
/// A JSON object of ciphertexts by key, the shape connector secrets, connector addresses and
/// platform settings credentials are stored in.
/// </summary>
public static class SecretMap
{
    /// <summary>The ciphertexts <paramref name="json"/> holds, by key; none for a blank or null column.</summary>
    public static Dictionary<string, string> Parse(string? json) =>
        string.IsNullOrEmpty(json)
            ? []
            : JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];

    /// <summary>
    /// Each ciphertext <paramref name="json"/> holds, decrypted once, by key: null for one that does
    /// not decrypt under the current instance key.
    /// </summary>
    public static Dictionary<string, string?> DecryptEach(this ISecretEncryptionService encryption, string? json) =>
        Parse(json).ToDictionary(
            entry => entry.Key,
            entry => encryption.TryDecrypt(entry.Value, out var plaintext) ? plaintext : null,
            StringComparer.Ordinal);

    /// <summary>Whether every ciphertext <paramref name="json"/> holds decrypts under the current instance key.</summary>
    public static bool DecryptsEvery(this ISecretEncryptionService encryption, string? json) =>
        encryption.DecryptEach(json).Values.All(plaintext => plaintext is not null);
}
