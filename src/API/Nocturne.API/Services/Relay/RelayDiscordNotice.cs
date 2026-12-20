using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Tells a member that Nocturne Relay holds no link for their Discord account, so the relay refuses
/// their Discord alerts (<c>not_linked</c>) and each one falls back. Running <c>/connect</c> with
/// this server's code in Discord links the account at the relay again.
/// </summary>
/// <remarks>
/// A link made before the instance used the relay, or one whose proof expired or the relay refused,
/// is linked here and not at the relay. The notice is keyed by the Discord account, and goes once a
/// Discord alert through the relay reaches that account, or once <see cref="RelayDiscordNoticeSweep"/>
/// finds that what it says is no longer so.
/// </remarks>
public interface IRelayDiscordNotice
{
    /// <summary>
    /// Raises the notice for the member whose Discord account a failed delivery went to. A delivery
    /// that is not a Discord direct message through the relay is ignored.
    /// </summary>
    Task RaiseAsync(Guid deliveryId, CancellationToken ct);

    /// <summary>Archives the notice for the member a delivered Discord direct message through the relay went to.</summary>
    Task ClearAsync(Guid deliveryId, CancellationToken ct);
}

internal sealed class RelayDiscordNotice(
    INocturneDbContextFactory contexts,
    IRelayDiscordStore store,
    IInAppNotificationService notifications,
    ILogger<RelayDiscordNotice> logger) : IRelayDiscordNotice
{
    internal const string Source = "relay-discord";

    /// <summary>The metadata key of the code a person types after <c>/connect</c>, present while the relay offers Discord.</summary>
    internal const string ConnectCodeKey = "connectCode";

    public async Task RaiseAsync(Guid deliveryId, CancellationToken ct)
    {
        if (await TargetOfAsync(deliveryId, ct) is not { } target)
            return;

        var record = await store.ReadAsync(ct);
        var metadata = new Dictionary<string, object>();
        if (record is { Offered: true, ConnectCode: { } code })
            metadata[ConnectCodeKey] = code;

        if (await notifications.CreateNotificationUnlessActiveAsync(
                target.Member.ToString(),
                InAppNotificationType.SystemRelayDiscordNotLinked,
                NotificationLabel.RelayDiscordNotLinked.ToWireString(),
                target.UserId,
                category: NotificationCategory.ActionRequired,
                source: Source,
                metadata: metadata,
                cancellationToken: ct))
            logger.LogWarning(
                "Nocturne Relay holds no link for a Discord account of member {SubjectId}, so its alerts fall back", target.Member);
    }

    public async Task ClearAsync(Guid deliveryId, CancellationToken ct)
    {
        if (await TargetOfAsync(deliveryId, ct) is not { } target)
            return;

        await notifications.ArchiveBySourceAsync(
            target.Member.ToString(),
            InAppNotificationType.SystemRelayDiscordNotLinked,
            target.UserId,
            NotificationArchiveReason.ConditionMet,
            ct);
    }

    private async Task<(Guid Member, string UserId)?> TargetOfAsync(Guid deliveryId, CancellationToken ct)
    {
        Guid tenantId;
        string userId;
        await using (var db = await contexts.CreateAsync(ct))
        {
            var delivery = await db.AlertDeliveries.AsNoTracking()
                .Where(d => d.Id == deliveryId && d.ViaRelay && d.ChannelType == ChannelType.DiscordDm)
                .Select(d => new { d.TenantId, d.Destination })
                .FirstOrDefaultAsync(ct);
            if (delivery is null)
                return null;
            tenantId = delivery.TenantId;
            userId = ChannelDestinations.LinkKey(ChannelType.DiscordDm, delivery.Destination);
        }

        await using var platform = await contexts.CreatePlatformAsync(ct);
        var member = await ChatLinks.ReachableOfTenant(platform, tenantId)
            .Where(d => d.Platform == RelayProtocol.DiscordPlatform && d.PlatformUserId == userId)
            .Select(d => (Guid?)d.NocturneUserId)
            .FirstOrDefaultAsync(ct);
        return member is { } subject ? (subject, userId) : null;
    }
}
