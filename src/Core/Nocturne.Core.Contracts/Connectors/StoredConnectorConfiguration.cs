namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// A connector's stored row, read and decrypted once, so every check a request makes judges the
/// same version of it.
/// </summary>
/// <param name="Response">The stored configuration with each address in full, as <see cref="IConnectorConfigurationService.GetConfigurationAsync"/> gives it.</param>
/// <param name="Unreadable">
/// Each address whose ciphertext does not decrypt under the current instance key, with that
/// ciphertext. It stays on the server: <paramref name="Response"/> names only the keys.
/// </param>
/// <param name="HoldsStoredSecret">Whether the row holds a saved secret.</param>
public sealed record StoredConnectorConfiguration(
    ConnectorConfigurationResponse Response,
    IReadOnlyList<UnreadableAddress> Unreadable,
    bool HoldsStoredSecret);
