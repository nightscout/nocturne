using System.Text.Json;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// Judgements over a stored connector configuration the caller already holds. Not a store: no
/// method reads or writes a configuration.
/// </summary>
public interface IConnectorConfigurationGuard
{
    /// <summary>
    /// The keys of <paramref name="configuration"/> a guarded caller (a delegated credential, or a
    /// caller who may not change the site's settings) may not save over <paramref name="stored"/>: a
    /// changed destination while the connector holds a secret, or a property that sends the tenant's
    /// records out turned on. The whole configuration is refused when the connector is unknown.
    /// </summary>
    Task<IReadOnlyList<string>> GetGuardedRefusalsAsync(
        string connectorName, JsonDocument configuration, StoredConnectorConfiguration? stored, CancellationToken ct);

    /// <summary>
    /// The keys of <paramref name="stored"/> a guarded caller may not change, whatever they save
    /// (<c>DelegatedConfigurationGuard.LockedKeys</c>). Empty for an unknown connector.
    /// </summary>
    Task<IReadOnlyList<string>> GetGuardedKeysAsync(string connectorName, StoredConnectorConfiguration stored, CancellationToken ct);

    /// <summary>
    /// Whether the instance's own settings hold a secret or send records for the connector, which
    /// guards its destination whatever a tenant stores or deletes. False for an unknown connector.
    /// </summary>
    Task<bool> IsGuardedByTheInstanceAsync(string connectorName, CancellationToken ct);
}
