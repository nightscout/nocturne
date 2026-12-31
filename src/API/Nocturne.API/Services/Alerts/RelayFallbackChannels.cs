using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Extensions;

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
    /// <summary>The channels as the tenant set them, less those that stopped; empty when it set none.</summary>
    Task<IReadOnlyList<RelayFallbackChannel>> ReadAsync(CancellationToken ct);

    /// <summary>
    /// Replaces the channels. As in a rule (<see cref="AlertRuleChannelWriter.ToWritesAsync"/>), a destination that
    /// is typed in is stamped with <paramref name="saver"/> and stops when their access ends, and a channel already
    /// set keeps the stamps it has. The secret of one is plaintext here and stored as ciphertext: null keeps the one
    /// of the channel already set, unless two were, and a blank one removes it.
    /// </summary>
    /// <exception cref="MemberAccessChangedException">The saver was read as a member and is one no longer.</exception>
    Task SaveAsync(IReadOnlyList<RelayFallbackChannel> channels, CredentialMaker? saver, CancellationToken ct);

    /// <summary>The channels an alert falls back to: the ones set, then each owner's in-app notifications not among them.</summary>
    Task<IReadOnlyList<AlertRuleChannelSnapshot>> ChannelsAsync(Guid tenantId, CancellationToken ct);
}

/// <inheritdoc />
internal sealed class RelayFallbackChannels(
    ITenantAlertSettingsRepository settings,
    ITenantOwnerResolver owners,
    ISecretEncryptionService encryption,
    TimeProvider clock) : IRelayFallbackChannels
{
    private readonly AlertRuleChannelWriter _writer = new(encryption);

    public async Task<IReadOnlyList<RelayFallbackChannel>> ReadAsync(CancellationToken ct) =>
        InUse(await settings.GetRelayFallbackChannelsAsync(ct));

    private IReadOnlyList<RelayFallbackChannel> InUse(IReadOnlyList<RelayFallbackChannel> stored)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return [.. stored.Where(c => c.IsUsable && !MembershipLiveness.HasEnded(c.StopsAt, now))];
    }

    public Task SaveAsync(IReadOnlyList<RelayFallbackChannel> channels, CredentialMaker? saver, CancellationToken ct)
    {
        var sent = channels.Select(c => (Channel: c, Ciphertext: _writer.EncryptSecret(c.Secret))).ToList();
        return settings.ChangeRelayFallbackChannelsAsync(
            saver,
            (stored, saves) =>
            {
                var set = InUse(stored).ToLookup(c => ChannelDestinations.Key(c.ChannelType, c.Destination));
                return [.. sent.Select(s =>
                {
                    var c = s.Channel;
                    var held = set[ChannelDestinations.Key(c.ChannelType, c.Destination)].ToList();
                    var secrets = held.Select(h => h.Secret).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
                    var channel = held.FirstOrDefault()
                        ?? (saves is not null && ChannelDestinations.IsTypedIn(c.ChannelType, recipientSubjectId: null)
                            ? new RelayFallbackChannel(c.ChannelType, c.Destination, saves.SubjectId, saves.AccessEndsAt)
                            : new RelayFallbackChannel(c.ChannelType, c.Destination));
                    return channel with { Secret = c.Secret is not null ? s.Ciphertext : secrets is [var kept] ? kept : null };
                })];
            },
            ct);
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
