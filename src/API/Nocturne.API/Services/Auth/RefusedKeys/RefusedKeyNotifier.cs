using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Auth.RefusedKeys;

/// <summary>
/// Brings the in-app notice of every owner of a site in line with its <see cref="RefusedKeyNotice"/>.
/// Each owner has at most one, updated in place, and one who dismissed it is left alone for
/// <see cref="RefusedKeyLog.Lifetime"/>. The dismissal is read from the stored notice, so it holds
/// after a restart.
/// </summary>
public class RefusedKeyNotifier(
    ITenantOwnerResolver owners,
    IInAppNotificationService notifications,
    IInAppNotificationRepository stored,
    ILogger<RefusedKeyNotifier> logger)
{
    internal const string Source = "refused-keys";

    /// <returns>Whether every owner's notice is up to date.</returns>
    public virtual async Task<bool> NotifyAsync(Guid tenantId, RefusedKeyNotice notice, CancellationToken ct)
    {
        var metadata = new Dictionary<string, object>
        {
            [NotificationParameters.RefusedCount] = notice.Count,
            [NotificationParameters.RefusedPausedMember] = notice.NamesPausedMember,
            [NotificationParameters.RefusedOnlyPausedMembers] = notice.IsOnlyOfPausedMembers,
            [NotificationParameters.RefusedKeys] = notice.Lines.Select(line => new Dictionary<string, object?>
            {
                ["count"] = line.Count,
                ["address"] = line.Source.Address,
                ["app"] = line.Source.App,
                ["key"] = EnumWireNames<RefusedKeyKind>.Of(line.Source.Kind),
                ["label"] = line.Source.Label,
            }).ToList(),
        };
        var closesAt = (notice.LastRefusedAt + RefusedKeyLog.Lifetime).UtcDateTime;

        var allTold = true;
        foreach (var owner in await owners.GetOwnerSubjectIdsAsync(tenantId, ct))
        {
            try
            {
                await NotifyOwnerAsync(owner, notice, metadata, closesAt, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not tell an owner of tenant {TenantId} about refused keys", tenantId);
                allTold = false;
            }
        }

        return allTold;
    }

    private async Task NotifyOwnerAsync(
        string owner, RefusedKeyNotice notice, Dictionary<string, object> metadata, DateTime closesAt, CancellationToken ct)
    {
        const InAppNotificationType type = InAppNotificationType.ApiKeyRefused;
        if (await notifications.ReplaceMetadataBySourceAsync(owner, type, Source, metadata, closesAt, ct))
            return;

        if (await stored.GetLastDismissedAtAsync(owner, type.ToWireString(), Source, ct) is { } dismissedAt
            && RefusedKeyLog.IsDismissed(new DateTimeOffset(dismissedAt, TimeSpan.Zero), notice.LastRefusedAt))
            return;

        await notifications.CreateNotificationUnlessActiveAsync(
            owner,
            type,
            NotificationLabel.KeyRefused.ToWireString(),
            Source,
            subtitle: NotificationLabel.KeyRefusedSubtitle.ToWireString(),
            metadata: metadata,
            expiresAt: closesAt,
            cancellationToken: ct);
    }
}
