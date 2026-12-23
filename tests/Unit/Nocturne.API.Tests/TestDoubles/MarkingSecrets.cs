using System.Diagnostics.CodeAnalysis;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// Marks what it encrypts, so a test can tell stored ciphertext from plaintext, and reads only that
/// back. Empty ciphertext decrypts to empty, as in the real service. Not configured, it encrypts
/// and decrypts nothing, as the real service does without an instance key. Another
/// <paramref name="mark"/> stands for another instance key.
/// </summary>
internal sealed class MarkingSecrets(bool configured = true, string mark = MarkingSecrets.Mark) : ISecretEncryptionService
{
    public const string Mark = "encrypted:";

    public bool IsConfigured => configured;

    public string Encrypt(string plaintext) =>
        configured ? mark + plaintext : throw new SecretEncryptionNotConfiguredException();

    public string Decrypt(string ciphertext) =>
        !configured ? throw new SecretEncryptionNotConfiguredException()
        : TryDecrypt(ciphertext, out var plaintext) ? plaintext
        : throw new ArgumentException("Invalid ciphertext format");

    public bool CanDecrypt(string? ciphertext) => TryDecrypt(ciphertext, out _);

    public bool TryDecrypt(string? ciphertext, [NotNullWhen(true)] out string? plaintext)
    {
        plaintext = !configured ? null
            : string.IsNullOrEmpty(ciphertext) ? string.Empty
            : ciphertext.StartsWith(mark, StringComparison.Ordinal) ? ciphertext[mark.Length..]
            : null;
        return plaintext is not null;
    }

    public Dictionary<string, string> EncryptSecrets(Dictionary<string, string> secrets) =>
        secrets.ToDictionary(s => s.Key, s => Encrypt(s.Value));

    public Dictionary<string, string> DecryptSecrets(Dictionary<string, string> encryptedSecrets) =>
        encryptedSecrets.ToDictionary(s => s.Key, s => Decrypt(s.Value));
}
