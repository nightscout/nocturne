using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The tenant's fallback channels for its chat channels (<c>tenant_alert_settings.fallback_channels</c>).
/// An alert that falls back goes to them and always to the in-app notifications of the tenant's
/// owners as well: a channel that was set may go through the relay since, may name a member who
/// left, or may go through the web app that failed with the relay, and an urgent low must still
/// reach someone.
/// </summary>
public interface IRelayFallbackChannels
{
    /// <summary>The channels as the tenant set them; empty when it set none.</summary>
    Task<IReadOnlyList<RelayFallbackChannel>> ReadAsync(CancellationToken ct);

    /// <summary>
    /// Replaces the channels. The secret of one is plaintext here and stored as ciphertext: null keeps the one
    /// stored for the same type and destination, unless two were, and a blank one removes it.
    /// </summary>
    Task SaveAsync(IReadOnlyList<RelayFallbackChannel> channels, CancellationToken ct);

    /// <summary>The channels an alert falls back to: the ones set, then each owner's in-app notifications not among them.</summary>
    Task<IReadOnlyList<AlertRuleChannelSnapshot>> ChannelsAsync(Guid tenantId, CancellationToken ct);
}

/// <inheritdoc />
internal sealed class RelayFallbackChannels(
    ITenantAlertSettingsRepository settings,
    ITenantOwnerResolver owners,
    ISecretEncryptionService encryption) : IRelayFallbackChannels
{
    private readonly AlertRuleChannelWriter _writer = new(encryption);

    public async Task<IReadOnlyList<RelayFallbackChannel>> ReadAsync(CancellationToken ct) =>
        [.. (await settings.GetRelayFallbackChannelsAsync(ct)).Where(c => c.IsUsable)];

    public async Task SaveAsync(IReadOnlyList<RelayFallbackChannel> channels, CancellationToken ct)
    {
        var stored = (await settings.GetRelayFallbackChannelsAsync(ct))
            .Where(c => c.Secret is not null)
            .GroupBy(c => ChannelDestinations.Key(c.ChannelType, c.Destination))
            .Select(g => (g.Key, Secrets: g.Select(c => c.Secret!).Distinct(StringComparer.Ordinal).ToArray()))
            .Where(g => g.Secrets.Length == 1)
            .ToDictionary(g => g.Key, g => g.Secrets[0]);
        await settings.SetRelayFallbackChannelsAsync(
            [
                .. channels.Select(c => c with
                {
                    Secret = c.Secret is null
                        ? stored.GetValueOrDefault(ChannelDestinations.Key(c.ChannelType, c.Destination))
                        : _writer.EncryptSecret(c.Secret),
                }),
            ], ct);
    }

    public async Task<IReadOnlyList<AlertRuleChannelSnapshot>> ChannelsAsync(Guid tenantId, CancellationToken ct)
    {
        var set = await ReadAsync(ct);
        var channels = set.Select((c, i) => Snapshot(c.ChannelType, c.Destination, i, c.Secret)).ToList();
        var told = set.Where(c => c.ChannelType == ChannelType.InApp)
            .Select(c => c.Destination)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in await owners.GetOwnerSubjectIdsAsync(tenantId, ct))
            if (told.Add(owner))
                channels.Add(Snapshot(ChannelType.InApp, owner, channels.Count));
        return channels;
    }

    private static AlertRuleChannelSnapshot Snapshot(ChannelType type, string destination, int order, string? secret = null) =>
        new(Guid.Empty, Guid.Empty, type, destination, null, order, Secret: secret);
}
