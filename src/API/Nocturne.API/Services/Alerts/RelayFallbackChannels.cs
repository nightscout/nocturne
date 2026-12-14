using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The tenant's fallback channels for Nocturne Relay (<c>tenant_alert_settings.fallback_channels</c>).
/// With none set, an alert falls back to the in-app notifications of the tenant's owners.
/// </summary>
public interface IRelayFallbackChannels
{
    /// <summary>The channels as the tenant set them; empty when it set none.</summary>
    Task<IReadOnlyList<RelayFallbackChannel>> ReadAsync(CancellationToken ct);

    Task SaveAsync(IReadOnlyList<RelayFallbackChannel> channels, CancellationToken ct);

    /// <summary>The channels an alert falls back to: the ones set, else the owners' in-app notifications.</summary>
    Task<IReadOnlyList<AlertRuleChannelSnapshot>> ChannelsAsync(Guid tenantId, CancellationToken ct);
}

/// <inheritdoc />
internal sealed class RelayFallbackChannels(
    ITenantAlertSettingsRepository settings,
    ITenantOwnerResolver owners) : IRelayFallbackChannels
{
    public async Task<IReadOnlyList<RelayFallbackChannel>> ReadAsync(CancellationToken ct) =>
        [.. (await settings.GetRelayFallbackChannelsAsync(ct)).Where(c => c.IsUsable)];

    public Task SaveAsync(IReadOnlyList<RelayFallbackChannel> channels, CancellationToken ct) =>
        settings.SetRelayFallbackChannelsAsync(channels, ct);

    public async Task<IReadOnlyList<AlertRuleChannelSnapshot>> ChannelsAsync(Guid tenantId, CancellationToken ct)
    {
        var set = await ReadAsync(ct);
        if (set.Count > 0)
            return [.. set.Select((c, i) => Snapshot(c.ChannelType, c.Destination, i))];

        var ownerIds = await owners.GetOwnerSubjectIdsAsync(tenantId, ct);
        return [.. ownerIds.Select((id, i) => Snapshot(ChannelType.InApp, id, i))];
    }

    private static AlertRuleChannelSnapshot Snapshot(ChannelType type, string destination, int order) =>
        new(Guid.Empty, Guid.Empty, type, destination, null, order);
}
