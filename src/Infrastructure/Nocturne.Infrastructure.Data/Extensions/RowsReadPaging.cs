using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Searches a long history for rows by a filter no index covers, a number of rows read to a statement.
/// </summary>
/// <remarks>
/// With the filter in the <c>WHERE</c>, a <c>LIMIT</c> counts the rows found: a history that holds few or none is read to
/// its end in one statement, which passes the command timeout. Here the filter is in the select list, so the statement
/// ends after the rows it read, whatever it found, and the next one goes on from the last of them.
/// </remarks>
public static class RowsReadPaging
{
    /// <summary>
    /// Reads the next <paramref name="size"/> of <paramref name="rows"/>, which the caller orders by a key an index led by
    /// the tenant holds, bounds to after <see cref="RowsReadPage{TKey}.Next"/> of the page before, and does not filter by
    /// anything that index does not hold.
    /// </summary>
    public static async Task<RowsReadPage<TKey>> ReadPageAsync<TEntity, TKey>(
        this IOrderedQueryable<TEntity> rows, int size, Expression<Func<TEntity, TKey>> key,
        Expression<Func<TEntity, bool>> found, CancellationToken ct)
        where TKey : struct
    {
        var row = key.Parameters[0];
        var read = Expression.Lambda<Func<TEntity, RowRead<TKey>>>(
            Expression.New(
                typeof(RowRead<TKey>).GetConstructor([typeof(TKey), typeof(bool?)])!,
                key.Body, Expression.Convert(ReplacingExpressionVisitor.Replace(found.Parameters[0], row, found.Body), typeof(bool?))),
            row);
        var page = await rows.Take(size).Select(read).ToListAsync(ct);
        return new RowsReadPage<TKey>(
            [.. page.Where(r => r.Found == true).Select(r => r.Key)], page.Count < size ? null : page[^1].Key);
    }

    /// <summary>
    /// <see cref="ReadPageAsync"/> page after page: the keys found in the order of the rows, which the caller stops
    /// reading once it has enough. <paramref name="rowsAfter"/> gives the ordered rows after a key.
    /// </summary>
    public static async IAsyncEnumerable<TKey> SearchAsync<TEntity, TKey>(
        TKey start, Func<TKey, IOrderedQueryable<TEntity>> rowsAfter, int size, Expression<Func<TEntity, TKey>> key,
        Expression<Func<TEntity, bool>> found, [EnumeratorCancellation] CancellationToken ct = default)
        where TKey : struct
    {
        TKey? after = start;
        while (after is { } position)
        {
            var page = await rowsAfter(position).ReadPageAsync(size, key, found, ct);
            foreach (var each in page.Found)
                yield return each;
            after = page.Next;
        }
    }

    /// <summary>The rows dated after <paramref name="position"/>, in order.</summary>
    public static IOrderedQueryable<TEntity> After<TEntity>(this IQueryable<TEntity> rows, TimedKey position)
        where TEntity : class, IV4TimeSeriesEntity
    {
        var (at, id) = position;
        return rows.Where(e => e.Timestamp >= at && (e.Timestamp > at || e.Id > id)).OrderBy(e => e.Timestamp).ThenBy(e => e.Id);
    }
}

/// <param name="Key">The row's key.</param>
/// <param name="Found">Null, which is not found, where SQL compares with a null.</param>
public readonly record struct RowRead<TKey>(TKey Key, bool? Found);

/// <param name="Found">The keys of the rows searched for, in the order of the page.</param>
/// <param name="Next">The last row read, found or not; null when the page reached the end.</param>
public sealed record RowsReadPage<TKey>(IReadOnlyList<TKey> Found, TKey? Next) where TKey : struct;

/// <summary>The key of a record in the order of its time.</summary>
public readonly record struct TimedKey(DateTime At, Guid Id)
{
    /// <summary>The position before every record.</summary>
    public static readonly TimedKey Start = new(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), Guid.Empty);
}
