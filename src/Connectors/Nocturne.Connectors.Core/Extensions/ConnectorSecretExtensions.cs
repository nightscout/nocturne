using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Connectors.Core.Extensions;

public static class ConnectorSecretExtensions
{
    /// <summary>
    ///     Merges updates into the secrets a run signs in with
    ///     (<see cref="BaseConnectorConfiguration.StoredSecrets"/>) and stores the result
    ///     (<see cref="IConnectorConfigurationService.SaveRuntimeSecretsAsync"/>). When someone has changed the
    ///     stored secrets since the run read them, theirs stay, nothing is written and
    ///     <see cref="BaseConnectorConfiguration.StoredSecretsReplaced"/> is set.
    /// </summary>
    /// <remarks>
    ///     Saving replaces the whole secrets document, so a connector that saves only the keys it
    ///     rotates at runtime would drop the credentials the user configured. Merging keeps them.
    /// </remarks>
    /// <param name="configService">The store to write.</param>
    /// <param name="config">The configuration of the run.</param>
    /// <param name="updates">
    ///     Keys to write. A null or empty value removes the key rather than storing a blank.
    /// </param>
    /// <param name="logger">Where a refusal to save is reported.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>True when the stored secrets changed and were saved.</returns>
    public static async Task<bool> MergeSecretsAsync(
        this IConnectorConfigurationService configService,
        BaseConnectorConfiguration config,
        IReadOnlyDictionary<string, string?> updates,
        ILogger logger,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(updates);

        var connectorName = ConnectorRegistrationAttribute.NameFor(config.GetType());
        if (config.StoredSecrets is not { } read)
        {
            logger.LogWarning(
                "Not saving {ConnectorName} secrets: this run read none, so it cannot tell whether they changed",
                connectorName);
            return false;
        }

        // A secret that cannot be decrypted comes back as an empty string under its own key.
        // Saving would re-encrypt that blank over ciphertext that may only be transiently
        // unreadable — for instance right after an instance key change — destroying the very
        // credentials this helper exists to preserve.
        var unreadable = read
            .Where(s => string.IsNullOrEmpty(s.Value) && !updates.ContainsKey(s.Key))
            .Select(s => s.Key)
            .ToList();
        if (unreadable.Count > 0)
        {
            // Declining is itself a problem when the caller was storing a rotated credential, so
            // this must be visible rather than looking like "nothing to do".
            logger.LogWarning(
                "Not saving {ConnectorName} secrets: {Keys} could not be read back, and writing "
                + "would overwrite them. Any credential rotated this cycle has been lost.",
                connectorName,
                string.Join(", ", unreadable));
            return false;
        }

        var merged = new Dictionary<string, string>(read);
        var changed = false;
        foreach (var (key, value) in updates)
            changed |= ApplySecret(merged, key, value);

        // Also with nothing to write, so that a run learns that its secrets were replaced.
        if (!await configService.SaveRuntimeSecretsAsync(connectorName, read, merged, ct))
        {
            config.MarkStoredSecretsReplaced();
            logger.LogInformation(
                "The {ConnectorName} secrets changed while it was syncing; kept them and dropped those of this sync",
                connectorName);
            return false;
        }

        config.HoldStoredSecrets(merged);
        return changed;
    }

    /// <summary>
    ///     <see cref="MergeSecretsAsync"/> for a credential a run has just rotated, where a store that
    ///     cannot be written is logged and the run goes on with the credential it holds.
    /// </summary>
    /// <returns>True when the stored secrets changed and were saved.</returns>
    public static async Task<bool> TryPersistSecretsAsync(
        this IConnectorConfigurationService configService,
        BaseConnectorConfiguration config,
        IReadOnlyDictionary<string, string?> updates,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            return await configService.MergeSecretsAsync(config, updates, logger, ct);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, ct))
        {
            logger.LogWarning(ex, "Failed to persist {ConnectorName} secrets",
                ConnectorRegistrationAttribute.NameFor(config.GetType()));
            return false;
        }
    }

    /// <summary>Whether two secrets documents hold the same keys with the same values.</summary>
    public static bool SameSecrets(IReadOnlyDictionary<string, string> one, IReadOnlyDictionary<string, string> other) =>
        one.Count == other.Count && one.All(s => other.TryGetValue(s.Key, out var value) && value == s.Value);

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
