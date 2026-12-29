using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

public class ConnectorConfigurationLoader<TConfig>(
    IConnectorRegistration<TConfig> registration,
    [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService,
    ILogger<ConnectorConfigurationLoader<TConfig>> logger,
    TimeProvider timeProvider)
    : IConnectorConfigurationLoader<TConfig>
    where TConfig : BaseConnectorConfiguration, new()
{
    private static readonly HashSet<string> s_secretNames =
        new(ConnectorConfigurationBinder.SecretKeyNames(typeof(TConfig)), StringComparer.OrdinalIgnoreCase);

    private readonly ConnectorConfigurationReader<TConfig> _reader = new(registration, configService);
    private readonly TimeProvider _timeProvider = timeProvider;

    public async Task<TConfig> LoadForTenantAsync(CancellationToken ct)
    {
        TConfig? config = null;
        var defaults = await _reader.DefaultsAsync(ct);

        try
        {
            config = await _reader.ReadConfigurationAsync(defaults, ct);
            if (config is null)
            {
                // No per-tenant configuration row exists, so this connector is not configured for
                // this tenant and must not sync. registration.Defaults sets Enabled = true (a C#
                // property initializer, not a deliberate opt-in); without this, every connector
                // would poll every tenant with empty credentials — producing auth failures and
                // "configuration not found" health-state noise across all tenants. The secrets live
                // on the same row, so there is nothing to read for them either.
                config = ConnectorConfigurationReader<TConfig>.Seed(defaults, null);
                config.StopSyncing(ConnectorSyncReason.NotSetUp, "Not syncing: the connector has no stored configuration.");
                return config;
            }

            await _reader.ApplySecretsAsync(config, null, ct);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex,
                "Failed to load database configuration for {ConnectorName}",
                registration.ConnectorName);
            config ??= ConnectorConfigurationReader<TConfig>.Seed(defaults, null);
            const string unreadable = "Not syncing: the stored settings failed to load.";
            config.StopSyncing(ConnectorSyncReason.UnreadableSettings, unreadable);
            await ReportNotSyncingAsync(ConnectorSyncReason.UnreadableSettings, unreadable, ct);
            return config;
        }

        if (config.Enabled && config.UnreadableAddresses.Count > 0)
        {
            const string unreadable = "Not syncing: a stored address does not decrypt under the instance key.";
            config.StopSyncing(ConnectorSyncReason.UnreadableAddress, unreadable);
            await ReportNotSyncingAsync(ConnectorSyncReason.UnreadableAddress, unreadable, ct);
        }

        // A connector can have a config row that is enabled yet missing its required credentials —
        // enabled via the UI toggle, saved before secrets were entered, or a required secret later
        // removed. Required secrets have been merged above, so if the connector is still missing
        // required configuration, syncing it would authenticate with empty credentials and fail
        // every cycle. Treat incomplete configuration as not configured and skip it, exactly like a
        // tenant that never configured the connector at all.
        if (config.Enabled)
        {
            var missing = config.MissingRequiredProperties();
            if (missing.Count > 0)
            {
                logger.LogDebug(
                    "{ConnectorName} is enabled but missing required configuration ({Missing}); skipping sync",
                    registration.ConnectorName, string.Join(", ", missing));

                // The tenant turned this connector on, so silence is the wrong answer: skipping with
                // only a debug log leaves it reporting healthy while it never syncs at all.
                var detail =
                    $"Not syncing: {string.Join(", ", missing)} {(missing.Count == 1 ? "is" : "are")} required "
                    + "but not configured.";
                var reason = config.LeavesOutInstanceSecrets
                             && missing.All(name => s_secretNames.Contains(name))
                    ? ConnectorSyncReason.OwnAddressNeedsOwnSecret
                    : !ReferenceEquals(defaults, registration.Defaults)
                      && missing.Except(registration.Defaults.MissingRequiredProperties()).Any()
                        ? ConnectorSyncReason.ServerSettingsForOneSite
                        : ConnectorSyncReason.NotSetUp;
                config.StopSyncing(reason, detail);
                await ReportNotSyncingAsync(reason, detail, ct);
            }
        }

        return config;
    }

    /// <summary>
    ///     Records why the connector is not syncing as its health state, so the tenant sees it. Written
    ///     only when it differs from what is already stored. This runs on every poll cycle, and
    ///     rewriting an unchanged message would be a needless write each time.
    /// </summary>
    private async Task ReportNotSyncingAsync(ConnectorSyncReason reason, string message, CancellationToken ct)
    {
        try
        {
            var health = await configService.GetHealthStateAsync(registration.ConnectorName, ct);
            if (health is { IsHealthy: false } && health.LastErrorReason == reason && health.LastErrorMessage == message)
                return;

            await configService.UpdateHealthStateAsync(
                registration.ConnectorName,
                lastErrorMessage: message,
                lastErrorReason: reason,
                lastErrorAt: _timeProvider.GetUtcNow().UtcDateTime,
                isHealthy: false,
                ct: ct);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, ct))
        {
            logger.LogWarning(ex,
                "Failed to record incomplete configuration for {ConnectorName}",
                registration.ConnectorName);
        }
    }
}
