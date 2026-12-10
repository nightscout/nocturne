using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// Holds the subjects a notice names against their deletion while the notice is inserted, so a
/// deletion that has scrubbed the tenant's notices (<see cref="NotificationSubjectNaming"/>) cannot be
/// followed by a notice that names the person it removed.
/// </summary>
/// <remarks>
/// Takes the rule of <see cref="MembershipLock"/>: the subject rows are taken <c>FOR KEY SHARE</c>
/// before they are read, so a write that meets a deletion holding the row waits for it and then finds
/// the subject gone. It runs in the transaction that inserts the notice, the only place the lock
/// outlasts the read that decides the notice.
/// </remarks>
internal static class NoticeNamedSubjects
{
    /// <summary>
    /// Locks the subjects <paramref name="notice"/> names and reports whether every one still exists.
    /// A type that names no one is not held. The context must be in a transaction.
    /// </summary>
    /// <returns>False when a named person or request is gone, so the notice is not filed.</returns>
    public static async Task<bool> HoldAsync(NocturneDbContext db, InAppNotification notice, CancellationToken ct)
    {
        if (!NotificationSubjectNaming.Pointers.TryGetValue(notice.Type, out var pointer))
            return true;

        switch (pointer)
        {
            case NoticeSubjectPointer.MembershipRequestId:
                return await HoldRequesterAsync(db, notice.SourceId, ct);
            case NoticeSubjectPointer.MetadataSubject:
                return await HoldNamedInMetadataAsync(db, notice.Metadata, ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(notice), pointer, "A pointer the notice naming does not hold");
        }
    }

    private static async Task<bool> HoldRequesterAsync(NocturneDbContext db, string? sourceId, CancellationToken ct)
    {
        if (!Guid.TryParse(sourceId, out var requestId))
            return false;

        var requester = await db.MembershipRequests.AsNoTracking()
            .Where(r => r.Id == requestId)
            .Select(r => (Guid?)r.SubjectId)
            .FirstOrDefaultAsync(ct);
        if (requester is not { } subjectId)
            return false;

        await db.LockSubjectRowSharedAsync(subjectId, ct);
        return await db.MembershipRequests.AnyAsync(r => r.Id == requestId, ct);
    }

    private static async Task<bool> HoldNamedInMetadataAsync(
        NocturneDbContext db, IReadOnlyDictionary<string, object>? metadata, CancellationToken ct)
    {
        var named = new[] { NotificationSubjectNaming.MemberSubjectIdKey, NotificationSubjectNaming.AddedBySubjectIdKey }
            .Select(key => metadata is not null && metadata.TryGetValue(key, out var value) && Guid.TryParse(value?.ToString(), out var id)
                ? id
                : (Guid?)null)
            .OfType<Guid>()
            .Distinct()
            .ToList();
        if (named.Count == 0)
            return true;

        await db.LockSubjectRowsSharedAsync(named, ct);
        return await db.Subjects.CountAsync(s => named.Contains(s.Id), ct) == named.Count;
    }
}
