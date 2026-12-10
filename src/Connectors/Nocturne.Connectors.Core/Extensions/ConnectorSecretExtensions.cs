using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Connectors.Core.Extensions;

public static class ConnectorSecretExtensions
{
    /// <summary>
    ///     Merges updates into a connector's stored secrets, for a connector's own write during a run
    ///     (<see cref="IConnectorConfigurationService.SaveRuntimeSecretsAsync"/>).
    /// </summary>
    /// <remarks>
    ///     Saving replaces the whole secrets document, so a connector that saves only the keys it
    ///     rotates at runtime would drop the credentials the user configured. Reading first and
    ///     writing the merged result keeps them.
    /// </remarks>
    /// <param name="configService">The store to read and write.</param>
    /// <param name="connectorName">The connector whose secrets are merged.</param>
    /// <param name="updates">
    ///     Keys to write. A null or empty value removes the key rather than storing a blank.
    /// </param>
    /// <param name="logger">Where a refusal to save is reported.</param>
    /// <param name="ct">Cancels the read and the write.</param>
    /// <returns>True when the stored secrets changed and were saved.</returns>
    public static async Task<bool> MergeSecretsAsync(
        this IConnectorConfigurationService configService,
        string connectorName,
        IReadOnlyDictionary<string, string?> updates,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(updates);

        var stored = await configService.GetSecretsAsync(connectorName, ct);

        // A secret that cannot be decrypted comes back as an empty string under its own key.
        // Saving would re-encrypt that blank over ciphertext that may only be transiently
        // unreadable — for instance right after an instance key change — destroying the very
        // credentials this helper exists to preserve.
        var unreadable = stored
            .Where(s => string.IsNullOrEmpty(s.Value) && !updates.ContainsKey(s.Key))
            .Select(s => s.Key)
            .ToList();
        if (unreadable.Count > 0)
        {
            // Declining is itself a problem when the caller was storing a rotated credential, so
            // this must be visible rather than looking like "nothing to do".
            logger?.LogWarning(
                "Not saving {ConnectorName} secrets: {Keys} could not be read back, and writing "
                + "would overwrite them. Any credential rotated this cycle has been lost.",
                connectorName,
                string.Join(", ", unreadable));
            return false;
        }

        var changed = false;
        foreach (var (key, value) in updates)
            changed |= ApplySecret(stored, key, value);

        if (!changed)
            return false;

        await configService.SaveRuntimeSecretsAsync(connectorName, stored, ct);
        return true;
    }

    /// <summary>
    ///     <see cref="MergeSecretsAsync"/> for a credential a run has just rotated, where a store that
    ///     cannot be written is logged and the run goes on with the credential it holds.
    /// </summary>
    /// <returns>True when the stored secrets changed and were saved.</returns>
    public static async Task<bool> TryPersistSecretsAsync(
        this IConnectorConfigurationService configService,
        string connectorName,
        IReadOnlyDictionary<string, string?> updates,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            return await configService.MergeSecretsAsync(connectorName, updates, logger, ct);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, ct))
        {
            logger.LogWarning(ex, "Failed to persist {ConnectorName} secrets", connectorName);
            return false;
        }
    }

    /// <summary>
    ///     Applies one secret to the document, removing the key when the value is gone.
    ///     Returns whether the document changed.
    /// </summary>
    public static bool ApplySecret(Dictionary<string, string> secrets, string key, string? value)
    {
        ArgumentNullException.ThrowIfNull(secrets);

        if (string.IsNullOrEmpty(value))
            return secrets.Remove(key);

        if (secrets.GetValueOrDefault(key) == value)
            return false;

        secrets[key] = value;
        return true;
    }
}
