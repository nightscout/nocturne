using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Platform.InstanceKey;

public sealed record UndecryptableConnector(string ConnectorName, string DisplayName);

/// <param name="RuleId">The id of the alert rule the channel belongs to, or null for a fallback channel.</param>
/// <param name="RuleName">The name of the alert rule the channel belongs to, or null for a fallback channel.</param>
/// <param name="Destination">
/// The channel's label, or the hosts it posts to when it has none. Empty when it has neither.
/// </param>
public sealed record UndecryptableAlertChannel(Guid? RuleId, string? RuleName, string Destination);

public sealed record UndecryptablePlatformSetting(string Category, bool Enabled);

public sealed record TenantUndecryptableSecrets(
    IReadOnlyList<UndecryptableConnector> Connectors,
    IReadOnlyList<UndecryptableAlertChannel> AlertChannels)
{
    public bool IsEmpty => Connectors.Count == 0 && AlertChannels.Count == 0;
}

/// <summary>
/// Finds the stored secrets the current instance key cannot decrypt. The share-link token is not
/// one of them: the link is checked by its hash, and the settings page already says when its stored
/// copy cannot be shown.
/// </summary>
public class UndecryptableSecretScanner(
    INocturneDbContextFactory contexts,
    IConnectorConfigurationRepository connectorConfigurations,
    IAlertRuleRepository alertRules,
    IRelayFallbackChannels fallbackChannels,
    ISecretEncryptionService encryption)
{
    /// <summary>
    /// The connector configurations and alert channels of the scope's tenant whose secrets do not
    /// decrypt, a connector's stored addresses (<see cref="ConnectorAddressStore"/>) among them.
    /// </summary>
    public async Task<TenantUndecryptableSecrets> ScanTenantAsync(CancellationToken cancellationToken)
    {
        var connectors = await connectorConfigurations.ListAsync(cancellationToken);

        var channels = await alertRules.GetChannelSecretsAsync(cancellationToken);

        var fallbacks = await fallbackChannels.ReadAsync(cancellationToken);

        return new TenantUndecryptableSecrets(
            connectors
                .Where(c => !encryption.DecryptsEvery(c.SecretsJson) || !encryption.DecryptsEvery(c.EncryptedAddressesJson))
                .Select(c => new UndecryptableConnector(
                    c.ConnectorName,
                    ConnectorMetadataService.GetByConnectorId(c.ConnectorName)?.DisplayName ?? c.ConnectorName))
                .ToList(),
            channels
                .Where(c => !encryption.CanDecrypt(c.Secret))
                .Select(c => new UndecryptableAlertChannel(
                    c.AlertRuleId, c.RuleName, c.DestinationLabel ?? Hosts(c.Destination)))
                .Concat(fallbacks
                    .Where(c => c.Secret is not null && !encryption.CanDecrypt(c.Secret))
                    .Select(c => new UndecryptableAlertChannel(null, null, Hosts(c.Destination))))
                .ToList());
    }

    /// <summary>The platform settings categories whose credentials do not decrypt.</summary>
    public async Task<IReadOnlyList<UndecryptablePlatformSetting>> ScanPlatformAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreatePlatformAsync(cancellationToken);
        var settings = await db.PlatformSettings.AsNoTracking()
            .Where(s => s.EncryptedJson != "{}")
            .OrderBy(s => s.Category)
            .Select(s => new { s.Category, s.Enabled, s.EncryptedJson })
            .ToListAsync(cancellationToken);

        return settings
            .Where(s => !encryption.DecryptsEvery(s.EncryptedJson))
            .Select(s => new UndecryptablePlatformSetting(s.Category, s.Enabled))
            .ToList();
    }

    /// <summary>
    /// The hosts only: a webhook URL can carry a token in its path. A destination that is not an
    /// absolute URI is left out rather than shown.
    /// </summary>
    private static string Hosts(string destination) => string.Join(", ", destination
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "")
        .Where(host => host.Length > 0));
}
