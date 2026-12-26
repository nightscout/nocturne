using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>Pages stored records in the order the server stored them (<see cref="IPumpSnapshotRepository.GetArrivalsAsync"/>).</summary>
/// <remarks>The update stamp is bounded beside the insert stamp for the reason <see cref="Services.Deduplication.LinkedRecordTypes.MissedOf{TEntity}"/> gives.</remarks>
internal static class StoredArrivals
{
    public static async Task<IReadOnlyList<StoredArrival>> ReadAsync<TEntity>(
        IQueryable<TEntity> rows, Expression<Func<TEntity, StoredArrival>> project, DateTime? storedAfter, int count,
        CancellationToken ct)
        where TEntity : V4TimeSeriesEntityBase
    {
        if (storedAfter is { } after)
            rows = rows.Where(e => e.SysCreatedAt > after && e.SysUpdatedAt > after);

        var first = await Ordered(rows).Take(count).Select(project).ToListAsync(ct);
        if (first.Count < count)
            return first;

        var last = first[^1].ArrivedAt;
        var together = await Ordered(rows.Where(e => e.SysCreatedAt == last)).Select(project).ToListAsync(ct);
        return [.. first.Where(a => a.ArrivedAt < last), .. together];
    }

    private static IQueryable<TEntity> Ordered<TEntity>(IQueryable<TEntity> rows) where TEntity : V4TimeSeriesEntityBase =>
        rows.OrderBy(e => e.SysCreatedAt).ThenBy(e => e.Timestamp).ThenBy(e => e.Id);
}
