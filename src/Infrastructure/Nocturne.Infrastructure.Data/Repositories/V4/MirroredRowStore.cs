using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// The rows of one context that <see cref="MirroredRows"/> describes, tracked and not saved yet.
/// </summary>
/// <param name="Copies">The live copy of each row sent, by the id it was sent under. A new one is not in the table yet.</param>
/// <param name="Added">The copies in <paramref name="Copies"/> that are new.</param>
/// <param name="Withdrawn">The live copies of rows sent before that the other instance no longer lists.</param>
/// <param name="Own">The live rows that are no copy.</param>
/// <param name="SkippedDeleted">How many rows were left out because their copy was deleted here.</param>
/// <param name="Rows">What the tenant holds once this is saved.</param>
internal sealed record MirroredEntities<TEntity>(
    IReadOnlyDictionary<Guid, TEntity> Copies,
    IReadOnlySet<TEntity> Added,
    IReadOnlyList<TEntity> Withdrawn,
    IReadOnlyList<TEntity> Own,
    int SkippedDeleted,
    MirroredRows Rows)
    where TEntity : class;

internal static class MirroredRowStore
{
    /// <summary>
    /// Finds or adds the copy of each of <paramref name="sent"/>, or answers null when the tenant copies none
    /// (<see cref="MirroredRows"/>).
    /// </summary>
    /// <param name="db">The context of the tenant.</param>
    /// <param name="sent">The rows of the other instance, each as an entity under the id it has there.</param>
    /// <param name="copiedBefore">
    /// The ids an earlier sync copied. The rows can all be replaced there between two syncs, which leaves none to
    /// recognize the copies by.
    /// </param>
    /// <param name="ct">Cancels the read.</param>
    public static async Task<MirroredEntities<TEntity>?> FindOrAddCopiesAsync<TEntity>(
        this NocturneDbContext db, IReadOnlyList<TEntity> sent, IReadOnlyCollection<Guid> copiedBefore, CancellationToken ct)
        where TEntity : class, ITenantScoped, ISoftDeletable, IIdentified
    {
        var tenant = db.TenantId;
        var stored = await db.Set<TEntity>().IncludingDeleted().ToListAsync(ct);
        var erased = await db.HeldKeysAsync<TEntity>(
            RecreationBlockKind.Id, sent.Select(row => LocalIdOf(row.Id).ToString()), ct);
        var byId = stored.ToDictionary(row => row.Id);
        var live = stored.Where(row => row.DeletedAt is null).ToList();

        var recognized = copiedBefore.Count > 0
            || erased.Count > 0
            || sent.Any(row => byId.ContainsKey(LocalIdOf(row.Id)));
        if (!recognized && (sent.Count == 0 || live.Count > 0))
            return null;

        var copies = new Dictionary<Guid, TEntity>();
        var added = new HashSet<TEntity>();
        var skippedDeleted = 0;
        foreach (var row in sent)
        {
            var (id, copyId) = (row.Id, LocalIdOf(row.Id));
            if (byId.TryGetValue(copyId, out var copy) && copy.DeletedAt is null)
            {
                copies[id] = copy;
            }
            else if (copy is not null || erased.Contains(copyId.ToString()))
            {
                skippedDeleted++;
            }
            else
            {
                row.Id = copyId;
                db.Add(row);
                added.Add(row);
                copies[id] = byId[copyId] = row;
            }
        }

        var current = copies.Values.Select(row => row.Id).ToHashSet();
        var earlier = copiedBefore.Select(LocalIdOf).ToHashSet();
        var withdrawn = live.Where(row => !current.Contains(row.Id) && earlier.Contains(row.Id)).ToList();
        return new MirroredEntities<TEntity>(
            copies, added, withdrawn,
            [.. live.Where(row => !current.Contains(row.Id) && !earlier.Contains(row.Id))],
            skippedDeleted,
            new MirroredRows(LocalIdOf, current.Concat(withdrawn.Select(row => row.Id)).ToHashSet()));

        // A device's or insulin's id is unique across tenants, and two tenants can mirror one instance.
        Guid LocalIdOf(Guid id) => RecordIdKey.ParseIdToGuid($"mirrored:{typeof(TEntity).Name}:{tenant}:{id}");
    }
}
