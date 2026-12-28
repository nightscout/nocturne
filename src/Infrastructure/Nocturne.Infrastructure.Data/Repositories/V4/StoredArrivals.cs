using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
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

    private readonly record struct Walked(DateTime At, StoredArrival Arrival);

    /// <param name="rows">The live records of the table.</param>
    /// <param name="wanted">Those to page.</param>
    /// <param name="project">What each is returned as.</param>
    /// <param name="from">The earliest date read.</param>
    /// <param name="storedAfter">Only records stored later are read; null reads them all.</param>
    /// <param name="count">The records returned, and with the last of them those stored at the same instant. Fewer only at the end.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<StoredArrival>> ReadAsync<TEntity>(
        IQueryable<TEntity> rows, Expression<Func<TEntity, bool>>? wanted, Expression<Func<TEntity, StoredArrival>> project,
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct)
        where TEntity : V4TimeSeriesEntityBase, IV4TimeSeriesEntity
    {
        var after = storedAfter ?? TimedKey.Start.At;
        var byStamp = after > from;
        var kept = new List<StoredArrival>();
        DateTime? cut = null;
        var cutAt = count + RowsPerPage;
        await foreach (var (_, arrival) in RowsReadPaging.SearchAsync(
            new Walked(byStamp ? after : from, new StoredArrival(Guid.Empty, default, default, null)), After, RowsPerPage,
            byStamp ? KeyAt(e => e.SysUpdatedAt) : KeyAt(e => e.Timestamp),
            ObservationWindow.Combine(Expression.AndAlso, e => e.Timestamp >= from && e.SysCreatedAt > after, wanted)!, ct))
        {
            if (arrival.ArrivedAt > cut)
                continue;
            kept.Add(arrival);
            if (kept.Count >= cutAt)
                KeepFirst();
        }

        KeepFirst();
        return kept;

        // A record stamped again during the walk is met twice. The cut waits for the list to double, since records stored
        // at one instant are kept together however many they are.
        void KeepFirst()
        {
            kept = [.. kept.DistinctBy(a => a.Id).OrderBy(a => a.ArrivedAt).ThenBy(a => a.At).ThenBy(a => a.Id)];
            if (kept.Count > count)
            {
                cut = kept[count - 1].ArrivedAt;
                kept.RemoveAll(a => a.ArrivedAt > cut);
            }

            cutAt = Math.Max(count + RowsPerPage, 2 * kept.Count);
        }

        Expression<Func<TEntity, Walked>> KeyAt(Expression<Func<TEntity, DateTime>> at) =>
            Expression.Lambda<Func<TEntity, Walked>>(
                Expression.New(
                    typeof(Walked).GetConstructor([typeof(DateTime), typeof(StoredArrival)])!,
                    ReplacingExpressionVisitor.Replace(at.Parameters[0], project.Parameters[0], at.Body), project.Body),
                project.Parameters);

        IOrderedQueryable<TEntity> After(Walked position)
        {
            var (at, id) = (position.At, position.Arrival.Id);
            return byStamp
                ? rows.Where(e => e.SysUpdatedAt >= at && (e.SysUpdatedAt > at || e.Id > id)).OrderBy(e => e.SysUpdatedAt).ThenBy(e => e.Id)
                : rows.After(new TimedKey(at, id));
        }
    }
}
