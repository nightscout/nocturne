using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Searches a long history for rows by a filter no index covers, a number of rows read to a statement.
/// </summary>
/// <remarks>
/// With the filter in the <c>WHERE</c>, a <c>LIMIT</c> counts the rows found: a history that holds few or none is read to
/// its end in one statement, which passes the command timeout. Here the filter is in the select list, so the statement
/// ends after the rows it read, whatever it found, and the next one goes on from the last of them.
/// </remarks>
internal static class RowsReadPaging
{
    /// <summary>
    /// Reads the next <paramref name="size"/> of <paramref name="rows"/>, which the caller orders by a key an index led by
    /// the tenant holds, bounds to after <see cref="RowsReadPage{TKey}.Next"/> of the page before, and does not filter by
    /// anything that index does not hold.
    /// </summary>
    /// <param name="rows">The rows from the position on.</param>
    /// <param name="size">Rows read.</param>
    /// <param name="read">Each row's key and whether it is one searched for.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<RowsReadPage<TKey>> ReadPageAsync<TEntity, TKey>(
        this IOrderedQueryable<TEntity> rows, int size, Expression<Func<TEntity, RowRead<TKey>>> read, CancellationToken ct)
        where TKey : struct
    {
        var page = await rows.Take(size).Select(read).ToListAsync(ct);
        return new RowsReadPage<TKey>(
            [.. page.Where(row => row.Found).Select(row => row.Key)], page.Count < size ? null : page[^1].Key);
    }
}

internal readonly record struct RowRead<TKey>(TKey Key, bool Found);

/// <param name="Found">The keys of the rows searched for, in the order of the page.</param>
/// <param name="Next">The last row read, found or not; null when the page reached the end.</param>
internal sealed record RowsReadPage<TKey>(IReadOnlyList<TKey> Found, TKey? Next) where TKey : struct;

/// <summary>The key of a record in the order of its time.</summary>
internal readonly record struct TimedKey(DateTime At, Guid Id)
{
    /// <summary>The position before every record.</summary>
    public static readonly TimedKey Start = new(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), Guid.Empty);
}
