using System.Diagnostics.CodeAnalysis;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// Marks what it encrypts, so a test can tell stored ciphertext from plaintext, and reads only that
/// back. Not configured, it encrypts and decrypts nothing, as the real service does without an
/// instance key. Another <paramref name="mark"/> stands for another instance key.
/// </summary>
internal sealed class MarkingSecrets(bool configured = true, string mark = MarkingSecrets.Mark) : ISecretEncryptionService
{
    public const string Mark = "encrypted:";

    public bool IsConfigured => configured;

    public string Encrypt(string plaintext) =>
        configured ? mark + plaintext : throw new SecretEncryptionNotConfiguredException();

    public string Decrypt(string ciphertext) => CanDecrypt(ciphertext)
        ? ciphertext[mark.Length..]
        : throw new ArgumentException("Invalid ciphertext format");

    public bool CanDecrypt(string? ciphertext) =>
        configured && ciphertext?.StartsWith(mark, StringComparison.Ordinal) == true;

    public bool TryDecrypt(string? ciphertext, [NotNullWhen(true)] out string? plaintext)
    {
        plaintext = CanDecrypt(ciphertext) ? ciphertext![mark.Length..] : null;
        return plaintext is not null;
    }

    public Dictionary<string, string> EncryptSecrets(Dictionary<string, string> secrets) =>
        secrets.ToDictionary(s => s.Key, s => Encrypt(s.Value));

    public Dictionary<string, string> DecryptSecrets(Dictionary<string, string> encryptedSecrets) =>
        encryptedSecrets.ToDictionary(s => s.Key, s => Decrypt(s.Value));
}
