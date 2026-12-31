using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// The deleted copies whose upstream documents stayed for a row that has left their duplicate group since
/// (<see cref="IKeepsStayedCopies"/>). Without them the next edit of the row is sent beside such a document, and upstream
/// counts the dose twice.
/// </summary>
/// <remarks>
/// A copy is found while its deleted row is kept, which the cleanup of deleted rows ends, as one still in the group is. After that its document, if upstream still has it, is not known here any more.
/// </remarks>
internal static class StayedCopies
{
    /// <summary>
    /// Keeps on a row of <paramref name="leaving"/> the deleted copies of its group, before their links go. Of a group that
    /// another live row stays in none is kept, since their documents are that row's, and of rows that leave
    /// together one takes them.
    /// </summary>
    public static Task KeepAsync(NocturneDbContext db, RecordType recordType, Guid[] leaving, CancellationToken ct) =>
        recordType switch
        {
            RecordType.Bolus => KeepInAsync(db, db.Boluses, recordType, leaving, ct),
            RecordType.CarbIntake => KeepInAsync(db, db.CarbIntakes, recordType, leaving, ct),
            _ => Task.CompletedTask,
        };

    private static async Task KeepInAsync<T>(
        NocturneDbContext db, IQueryable<T> rows, RecordType recordType, Guid[] leaving, CancellationToken ct)
        where T : class, IKeepsStayedCopies
    {
        var groups = (await DuplicateGroupPrimaries.GroupLinksAsync(db, recordType, leaving, ct))
            .GroupBy(link => link.CanonicalId, link => link.RecordId)
            .Where(group => group.Count() > 1)
            .ToList();
        if (groups.Count == 0)
            return;

        Guid[] ids = [.. groups.SelectMany(group => group).Distinct()];
        var members = await rows.IncludingDeleted().AsNoTracking()
            .Where(e => ids.Contains(e.Id))
            .Select(e => new { e.Id, Live = e.DeletedAt == null, e.WriteBackSentFingerprint, e.StayedCopyIds })
            .ToDictionaryAsync(e => e.Id, ct);
        foreach (var group in groups)
        {
            var stored = group.Where(members.ContainsKey).Select(id => members[id]).ToList();
            var live = stored.Where(e => e.Live).ToList();
            if (live.Count == 0 || live.Exists(e => !leaving.Contains(e.Id)))
                continue;

            var holder = live.MinBy(e => e.Id)!;
            Guid[] stayed =
            [
                .. stored.Where(e => !e.Live && WriteBackFingerprint.SendAccepted(e.WriteBackSentFingerprint)).Select(e => e.Id)
                    .Concat(stored.SelectMany(e => e.StayedCopyIds ?? [])).Distinct().Order(),
            ];
            if (stayed.Length > 0 && !stayed.SequenceEqual(holder.StayedCopyIds ?? []))
                await rows.Where(e => e.Id == holder.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.StayedCopyIds, stayed), ct);
        }
    }

    /// <summary>
    /// The links that put what the rows of <paramref name="links"/> and <paramref name="ids"/> keep back into the group of
    /// each. A row in no group makes one of its own. A copy that is live again is a record of its own, and gets none.
    /// </summary>
    public static async Task<IReadOnlyList<GroupLink>> LinksAsync(
        NocturneDbContext db, Guid[] ids, IReadOnlyList<GroupLink> links, CancellationToken ct) =>
        [
            .. await LinksInAsync(db, db.Boluses, RecordType.Bolus, ids, links, ct),
            .. await LinksInAsync(db, db.CarbIntakes, RecordType.CarbIntake, ids, links, ct),
        ];

    /// <summary>The links that put each of <paramref name="copies"/> into one group with each live row that keeps it.</summary>
    /// <remarks>What a row keeps is one text, which no query looks into, but few rows keep any.</remarks>
    public static async Task<IReadOnlyList<GroupLink>> LinksOfCopiesAsync(NocturneDbContext db, Guid[] copies, CancellationToken ct) =>
        copies.Length == 0
            ? []
            :
            [
                .. await LinksOfCopiesInAsync(db.Boluses, RecordType.Bolus, copies, ct),
                .. await LinksOfCopiesInAsync(db.CarbIntakes, RecordType.CarbIntake, copies, ct),
            ];

    private static async Task<IEnumerable<GroupLink>> LinksOfCopiesInAsync<T>(
        IQueryable<T> rows, RecordType recordType, Guid[] copies, CancellationToken ct)
        where T : class, IKeepsStayedCopies
    {
        var key = RecordTypeKeys.Key(recordType);
        var keeping = await rows.IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt == null && e.StayedCopyIds != null)
            .Select(e => new { e.Id, e.StayedCopyIds })
            .ToListAsync(ct);
        return keeping.Where(row => row.StayedCopyIds!.Any(copies.Contains))
            .SelectMany(row => row.StayedCopyIds!.Where(copies.Contains).Prepend(row.Id)
                .Select(member => new GroupLink(key, row.Id, member, IsPrimary: false, DataSource: "")));
    }

    private static async Task<IReadOnlyList<GroupLink>> LinksInAsync<T>(
        NocturneDbContext db, IQueryable<T> rows, RecordType recordType, Guid[] ids, IReadOnlyList<GroupLink> links, CancellationToken ct)
        where T : class, IKeepsStayedCopies
    {
        var key = RecordTypeKeys.Key(recordType);
        var groupsOf = links.Where(link => link.RecordType == key).ToLookup(link => link.RecordId, link => link.CanonicalId);
        Guid[] read = [.. ids.Union(groupsOf.Select(row => row.Key))];
        var stored = rows.IncludingDeleted().AsNoTracking();
        var keeping = await db.LookUpPlannedForAsync(
            read.Length,
            token => stored
                .Where(e => read.Contains(e.Id) && e.StayedCopyIds != null)
                .Select(e => new { e.Id, e.StayedCopyIds })
                .ToListAsync(token),
            ct);
        if (keeping.Count == 0)
            return [];

        Guid[] kept = [.. keeping.SelectMany(e => e.StayedCopyIds!).Distinct()];
        var deleted = (await stored.Where(e => kept.Contains(e.Id) && e.DeletedAt != null).Select(e => e.Id).ToListAsync(ct)).ToHashSet();
        return
        [
            .. keeping.SelectMany(row =>
            {
                var copies = row.StayedCopyIds!.Where(deleted.Contains);
                return groupsOf[row.Id].Any()
                    ? groupsOf[row.Id].SelectMany(group => copies.Select(copy => Link(group, copy)))
                    : copies.Prepend(row.Id).Select(member => Link(row.Id, member));
            }),
        ];

        GroupLink Link(Guid group, Guid member) => new(key, group, member, IsPrimary: false, DataSource: "");
    }
}
