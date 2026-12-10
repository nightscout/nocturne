namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// A secret was to be encrypted or decrypted while <see cref="ISecretEncryptionService.IsConfigured"/> is false.
/// </summary>
public sealed class SecretEncryptionNotConfiguredException()
    : InvalidOperationException("Secret encryption is not configured. Ensure instance key is set.");
