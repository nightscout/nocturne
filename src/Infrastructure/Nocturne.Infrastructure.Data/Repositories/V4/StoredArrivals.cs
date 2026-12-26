using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>Pages stored records in the order the server stored them (<see cref="IPumpSnapshotRepository.GetArrivalsAsync"/>).</summary>
/// <remarks>
/// No index holds that order, so every record that can be next is walked (<see cref="RowsReadPaging"/>), and the first
/// stored are kept. The walk goes by the later bound: by date from <c>from</c>, or by the update stamp from
/// <c>storedAfter</c>, for the reason <see cref="Services.Deduplication.LinkedRecordTypes.MissedOf{TEntity}"/> gives.
/// </remarks>
internal static class StoredArrivals
{
    private const int RowsPerPage = 10_000;

    private readonly record struct Arrival(DateTime WalkedAt, Guid Id, DateTime ArrivedAt, DateTime At);

    public static async Task<IReadOnlyList<StoredArrival>> ReadAsync<TEntity>(
        NocturneDbContext ctx, IQueryable<TEntity> rows, Expression<Func<TEntity, StoredArrival>> project, DateTime from,
        DateTime? storedAfter, int count, CancellationToken ct)
        where TEntity : V4TimeSeriesEntityBase, IV4TimeSeriesEntity
    {
        var after = storedAfter ?? TimedKey.Start.At;
        var byStamp = after > from;
        var kept = new List<Arrival>();
        await foreach (var arrival in RowsReadPaging.SearchAsync(
            new Arrival(byStamp ? after : from, Guid.Empty, default, default), After, RowsPerPage,
            byStamp
                ? e => new Arrival(e.SysUpdatedAt, e.Id, e.SysCreatedAt, e.Timestamp)
                : e => new Arrival(e.Timestamp, e.Id, e.SysCreatedAt, e.Timestamp),
            e => e.Timestamp >= from && e.SysCreatedAt > after, ct))
        {
            kept.Add(arrival);
            if (kept.Count >= count + RowsPerPage)
                KeepFirst();
        }

        KeepFirst();
        var arrivals = new List<StoredArrival>(kept.Count);
        foreach (var ids in kept.Select(a => a.Id).Chunk(RowsPerPage))
        {
            arrivals.AddRange(await ctx.ReadPlannedForAsync(
                ids.Length, token => rows.Where(e => ids.Contains(e.Id)).Select(project).ToListAsync(token), ct));
        }

        return [.. arrivals.OrderBy(a => a.ArrivedAt).ThenBy(a => a.At).ThenBy(a => a.Id)];

        // Those stored together are one upload, so the last instant is kept whole.
        void KeepFirst()
        {
            kept.Sort((a, b) => a.ArrivedAt.CompareTo(b.ArrivedAt));
            if (kept.Count > count)
            {
                var last = kept[count - 1].ArrivedAt;
                kept.RemoveAll(a => a.ArrivedAt > last);
            }
        }

        IOrderedQueryable<TEntity> After(Arrival position)
        {
            var (at, id, _, _) = position;
            return byStamp
                ? rows.Where(e => e.SysUpdatedAt >= at && (e.SysUpdatedAt > at || e.Id > id)).OrderBy(e => e.SysUpdatedAt).ThenBy(e => e.Id)
                : rows.After(new TimedKey(at, id));
        }
    }
}
