using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Notifications.External;

/// <summary>
/// The instance's record of the notices senders outside Nocturne sent (<c>external_notifications</c>):
/// one row per sender, tenant, member and key, kept after the notification is cleaned up.
/// </summary>
public interface IExternalNotificationLedger
{
    /// <summary>
    /// Records the key for each of <paramref name="recipients"/> who has no row for it yet, and returns the
    /// rows of the key. A withdrawn key is recorded for no one else. With <paramref name="dailyLimit"/>, a
    /// key the sender has not used on the tenant is refused while the sender used
    /// <paramref name="dailyLimit"/> other keys there in the last day. A new row of a member in
    /// <paramref name="mutedBy"/> is recorded as held back: its key is used, and no notice is to be made for
    /// it. Senders on one tenant are serialised, so two sends of one key record it once. A row whose
    /// notification was not made within <see cref="ExternalNotificationLedger.ClaimBound"/> of its last claim
    /// is of a send that stopped: it is claimed again, under a new id, and is no new key.
    /// </summary>
    Task<ExternalNotificationClaim> ClaimAsync(
        ExternalNotificationSender sender,
        Guid tenantId,
        string key,
        IReadOnlyList<Guid> recipients,
        IReadOnlySet<Guid> mutedBy,
        int? dailyLimit,
        DateTime now,
        CancellationToken ct);

    /// <summary>
    /// Restarts <see cref="ExternalNotificationLedger.ClaimBound"/> of a claimed row before its
    /// notification is made. False when it is no longer this send's to make: withdrawn, or claimed again.
    /// </summary>
    Task<bool> RenewAsync(Guid entryId, DateTime now, CancellationToken ct);

    /// <summary>
    /// Records the notification a claimed row created, and returns whether it still stands: false when
    /// the sender withdrew it, or another send claimed the row, while the notification was being made.
    /// </summary>
    Task<bool> RecordNotificationAsync(Guid entryId, Guid notificationId, CancellationToken ct);

    /// <summary>
    /// Removes those of the claimed rows that have no notification, so the next send makes it. A
    /// withdrawn row stays: its key is used.
    /// </summary>
    Task ReleaseAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct);

    /// <summary>Every row of the key on the tenant, withdrawn ones included.</summary>
    Task<IReadOnlyList<ExternalNotificationEntry>> ListAsync(
        ExternalNotificationSender sender, Guid tenantId, string key, CancellationToken ct);

    /// <summary>Marks a row withdrawn at <paramref name="now"/>; false when it already was.</summary>
    Task<bool> MarkWithdrawnAsync(Guid entryId, DateTime now, CancellationToken ct);
}

/// <summary>
/// One member's row of a key; <paramref name="IsNew"/> says whether this claim recorded it, and
/// <paramref name="IsMuted"/> whether the notice was held back because the member had muted the sender.
/// </summary>
public sealed record ExternalNotificationEntry(
    Guid Id,
    Guid SubjectId,
    Guid? NotificationId,
    DateTime? WithdrawnAt,
    bool IsNew,
    bool IsMuted = false);

/// <summary>The rows of a claim, or when the sender may claim a new key again.</summary>
public sealed record ExternalNotificationClaim(
    IReadOnlyList<ExternalNotificationEntry> Entries,
    TimeSpan? RetryAfter)
{
    public bool IsRateLimited => RetryAfter is not null;
}

public sealed class ExternalNotificationLedger(INocturneDbContextFactory contexts) : IExternalNotificationLedger
{
    /// <summary>Serialises the claims of one sender on one tenant.</summary>
    private const int ClaimLockClass = 0x4E58_4E54;

    /// <summary>
    /// How long a claim with no notification counts as a send still at work. It covers the making of one
    /// notification, not of all: each is renewed before its own is made.
    /// </summary>
    public static readonly TimeSpan ClaimBound = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    public async Task<ExternalNotificationClaim> ClaimAsync(
        ExternalNotificationSender sender,
        Guid tenantId,
        string key,
        IReadOnlyList<Guid> recipients,
        IReadOnlySet<Guid> mutedBy,
        int? dailyLimit,
        DateTime now,
        CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.LockForTransactionAsync(ClaimLockClass, $"{sender.KindName}:{sender.Id}:{tenantId}", token);

                var existing = await Rows(db, sender, tenantId)
                    .Where(n => n.Key == key)
                    .Select(n => new ExternalNotificationEntry(n.Id, n.SubjectId, n.NotificationId, n.WithdrawnAt, false, n.MutedAt != null))
                    .ToListAsync(token);
                if (existing.Any(e => e.WithdrawnAt is not null))
                    return new ExternalNotificationClaim(existing, null);
                var isNewKey = existing.Count == 0;

                var claimedAgain = existing.Where(e => recipients.Contains(e.SubjectId)).Select(e => e.Id).ToList();
                var stoppedBy = now - ClaimBound;
                var stopped = await Unmade(db)
                    .Where(n => claimedAgain.Contains(n.Id) && n.SysCreatedAt <= stoppedBy)
                    .Select(n => n.Id)
                    .ToListAsync(token);
                foreach (var id in stopped)
                {
                    if (await Unmade(db).Where(n => n.Id == id).ExecuteDeleteAsync(token) == 1)
                        existing.RemoveAll(e => e.Id == id);
                }

                var missing = recipients.Distinct().Where(r => existing.All(e => e.SubjectId != r)).ToList();

                if (dailyLimit is { } limit && isNewKey && missing.Count > 0)
                {
                    var since = now - Day;
                    var firstSends = await Rows(db, sender, tenantId)
                        .Where(n => n.SysCreatedAt > since)
                        .GroupBy(n => n.Key)
                        .Select(g => g.Min(n => n.SysCreatedAt))
                        .OrderBy(at => at)
                        .ToListAsync(token);

                    if (firstSends.Count >= limit)
                    {
                        var freesAt = firstSends[firstSends.Count - limit] + Day;
                        return new ExternalNotificationClaim([], freesAt - now);
                    }
                }

                var claimed = new List<ExternalNotificationEntry>();
                foreach (var subjectId in missing)
                {
                    var id = Guid.CreateVersion7();
                    DateTime? mutedAt = mutedBy.Contains(subjectId) ? now : null;
                    var inserted = await db.Database.ExecuteSqlAsync(
                        $"""
                        INSERT INTO external_notifications
                            (id, sender_kind, sender_id, sender_name, tenant_id, subject_id, key, grant_id, sys_created_at, muted_at)
                        VALUES
                            ({id}, {sender.KindName}, {sender.Id}, {sender.Name}, {tenantId}, {subjectId}, {key}, {sender.GrantId}, {now}, {mutedAt})
                        ON CONFLICT (sender_kind, sender_id, tenant_id, subject_id, key) DO NOTHING
                        """,
                        token);
                    if (inserted == 1)
                        claimed.Add(new ExternalNotificationEntry(id, subjectId, null, null, true, mutedAt is not null));
                }

                return new ExternalNotificationClaim([.. existing, .. claimed], null);
            },
            verifySucceeded: async (claim, token) =>
            {
                var ids = claim.Entries.Where(e => e.IsNew).Select(e => e.Id).ToList();
                return ids.Count == 0
                    || await db.ExternalNotifications.CountAsync(n => ids.Contains(n.Id), token) == ids.Count;
            },
            ct: ct);
    }

    public async Task<bool> RenewAsync(Guid entryId, DateTime now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await Unmade(db)
            .Where(n => n.Id == entryId)
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.SysCreatedAt, now), ct) == 1;
    }

    public async Task<bool> RecordNotificationAsync(Guid entryId, Guid notificationId, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var entry = await db.ExternalNotifications.SingleOrDefaultAsync(n => n.Id == entryId, ct);
        if (entry is null)
            return await db.ExternalNotifications.AnyAsync(n => n.NotificationId == notificationId && n.WithdrawnAt == null, ct);
        entry.NotificationId = notificationId;
        await db.SaveChangesAsync(ct);
        return entry.WithdrawnAt is null;
    }

    public async Task ReleaseAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        await Unmade(db).Where(n => entryIds.Contains(n.Id)).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<ExternalNotificationEntry>> ListAsync(
        ExternalNotificationSender sender, Guid tenantId, string key, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await Rows(db, sender, tenantId)
            .Where(n => n.Key == key)
            .OrderBy(n => n.SysCreatedAt)
            .Select(n => new ExternalNotificationEntry(n.Id, n.SubjectId, n.NotificationId, n.WithdrawnAt, false, n.MutedAt != null))
            .ToListAsync(ct);
    }

    public async Task<bool> MarkWithdrawnAsync(Guid entryId, DateTime now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var entry = await db.ExternalNotifications.SingleOrDefaultAsync(n => n.Id == entryId, ct);
        if (entry is null || entry.WithdrawnAt is not null)
            return false;
        entry.WithdrawnAt = now;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The claims that stand with a notification still to be made, which one held back by a mute never has.</summary>
    private static IQueryable<ExternalNotificationEntity> Unmade(Infrastructure.Data.NocturneDbContext db) =>
        db.ExternalNotifications.Where(n => n.NotificationId == null && n.WithdrawnAt == null && n.MutedAt == null);

    private static IQueryable<ExternalNotificationEntity> Rows(
        Infrastructure.Data.NocturneDbContext db, ExternalNotificationSender sender, Guid tenantId) =>
        db.ExternalNotifications.AsNoTracking()
            .Where(n => n.SenderKind == sender.KindName && n.SenderId == sender.Id && n.TenantId == tenantId);
}
