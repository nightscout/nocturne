namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// A secret was to be stored while <see cref="ISecretEncryptionService.IsConfigured"/> is false.
/// </summary>
public sealed class SecretEncryptionNotConfiguredException(string message) : InvalidOperationException(message);
