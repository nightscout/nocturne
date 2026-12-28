using System.Text.Json.Nodes;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// Stores each tenant's connector configurations: the configuration and its encrypted secrets, the
/// health a sync reports, and the two slots of connector state (<see cref="ConnectorStateSlots"/>). A connector
/// name is matched in its canonical spelling (<see cref="ConnectorNames.Canonical"/>).
/// </summary>
/// <remarks>
/// <c>connector_configurations</c> is tenant-scoped, so every method reads and writes the scope's
/// tenant, except <see cref="ListForTenantAsync"/>. Each write changes only the columns its intent
/// names, so a health report or state written by a running sync never undoes a configuration save
/// that lands meanwhile.
/// </remarks>
public interface IConnectorConfigurationRepository
{
    /// <summary>The connector's configuration, or null when the tenant has none.</summary>
    Task<ConnectorConfigurationRecord?> FindAsync(string connectorName, CancellationToken ct);

    /// <summary>Every connector configuration of the tenant, by connector name.</summary>
    Task<IReadOnlyList<ConnectorConfigurationRecord>> ListAsync(CancellationToken ct);

    /// <summary>
    /// Every connector configuration of <paramref name="tenantId"/>, by connector name, for a
    /// platform-admin caller whose scope has not resolved that tenant.
    /// </summary>
    Task<IReadOnlyList<ConnectorConfigurationRecord>> ListForTenantAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Whether the tenant has configured any connector.</summary>
    Task<bool> AnyAsync(CancellationToken ct);

    /// <summary>
    /// Stores <paramref name="configurationJson"/> as the connector's configuration and
    /// <paramref name="encryptedAddressesJson"/>, already encrypted, as its full addresses, in one
    /// write, creating its row with no secrets when there is none. A stored row that has an
    /// <c>enabled</c> key keeps it, whatever the document carries; a row with none, and a new row,
    /// take the document's (<see cref="ConnectorEnabledKey"/>). The key is stored spelled <c>enabled</c>.
    /// </summary>
    Task<ConnectorConfigurationRecord> SaveConfigurationAsync(
        string connectorName, string configurationJson, string? encryptedAddressesJson, string? modifiedBy, CancellationToken ct);

    /// <summary>
    /// <see cref="SaveConfigurationAsync"/> while the row is still the one last modified at
    /// <paramref name="readLastModified"/>, or there is still none when that is null. Null, with nothing
    /// written, when a configuration, a secret or the enabled flag was saved, or the row deleted, since.
    /// </summary>
    Task<ConnectorConfigurationRecord?> SaveConfigurationUnchangedAsync(
        string connectorName, string configurationJson, string? encryptedAddressesJson, string? modifiedBy,
        DateTimeOffset? readLastModified, CancellationToken ct);

    /// <summary>
    /// <see cref="SaveConfigurationAsync"/> together with <see cref="SaveSecretsAsync"/>, in one write.
    /// </summary>
    Task<ConnectorConfigurationRecord> SaveConfigurationWithSecretsAsync(
        string connectorName, string configurationJson, string? encryptedAddressesJson, string secretsJson, string? modifiedBy,
        CancellationToken ct);

    /// <summary>
    /// Replaces the connector's configuration and full addresses while its configuration is still
    /// <paramref name="readConfigurationJson"/>, leaving who modified it and when as they are; false
    /// when the row is gone or its configuration has changed since it was read.
    /// </summary>
    Task<bool> SealAddressesAsync(
        string connectorName, string readConfigurationJson, string configurationJson, string encryptedAddressesJson, CancellationToken ct);

    /// <summary>
    /// Stores <paramref name="secretsJson"/>, already encrypted, as the connector's secrets, creating
    /// its row with an empty configuration when there is none.
    /// </summary>
    Task<ConnectorConfigurationRecord> SaveSecretsAsync(
        string connectorName, string secretsJson, string? modifiedBy, CancellationToken ct);

    /// <summary>
    /// Replaces the connector's encrypted secrets while they are still <paramref name="readSecretsJson"/>;
    /// false when the row is gone or its secrets have changed since they were read.
    /// </summary>
    Task<bool> ReplaceSecretsAsync(
        string connectorName, string readSecretsJson, string secretsJson, string? modifiedBy, CancellationToken ct);

    /// <summary>
    /// Sets the <c>enabled</c> key of the connector's configuration, keeping its other keys, and
    /// creating its row when there is none.
    /// </summary>
    Task<ConnectorConfigurationRecord> SetActiveAsync(
        string connectorName, bool isActive, string? modifiedBy, CancellationToken ct);

    /// <summary>Deletes the connector's configuration; the deleted row, or null when there was none.</summary>
    Task<ConnectorConfigurationRecord?> DeleteAsync(string connectorName, CancellationToken ct);

    /// <summary>Applies a sync's health report; the row as stored, or null when there is none.</summary>
    Task<ConnectorConfigurationRecord?> RecordHealthAsync(
        string connectorName, ConnectorHealthUpdate update, CancellationToken ct);

    /// <summary>
    /// The JSON stored under <paramref name="key"/> in the connector's vendor state, or null when there
    /// is none. Vendor state that is not a JSON object reads as empty.
    /// </summary>
    Task<JsonNode?> GetVendorStateAsync(string connectorName, string key, CancellationToken ct);

    /// <summary>
    /// Stores <paramref name="value"/> under <paramref name="key"/> in the vendor state, leaving the
    /// connector's other keys; false when the connector has no configuration.
    /// </summary>
    Task<bool> SetVendorStateAsync(string connectorName, string key, JsonNode value, CancellationToken ct);

    /// <summary>
    /// Removes what is stored under <paramref name="key"/> in the vendor state, leaving the connector's
    /// other keys; false when the connector has no configuration.
    /// </summary>
    Task<bool> RemoveVendorStateAsync(string connectorName, string key, CancellationToken ct);

    /// <summary>The connector's resume state, a map of named UTC times; empty when none is held.</summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetResumeStateAsync(string connectorName, CancellationToken ct);

    /// <summary>
    /// Applies <paramref name="changes"/> to the resume state in one statement: a key with a time is
    /// stored, a key with null removed, and every other key kept. False when the connector has no
    /// configuration.
    /// </summary>
    Task<bool> SetResumeStateAsync(
        string connectorName, IReadOnlyDictionary<string, DateTime?> changes, CancellationToken ct);

    /// <summary>
    /// Empties the named slots, except a list of <see cref="ConnectorVendorStateKeys.ProfileZones"/> that reads
    /// (<see cref="ConnectorProfileZone.TryReadList"/>); false when the connector has no configuration.
    /// </summary>
    Task<bool> ClearStateAsync(string connectorName, ConnectorStateSlots slots, CancellationToken ct);
}
