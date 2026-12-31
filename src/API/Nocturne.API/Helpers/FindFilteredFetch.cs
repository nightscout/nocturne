using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Helpers;

/// <summary>
/// Pages a source, in the order its read asks for, through a find's in-memory conditions, for the
/// reads whose limit cannot be pushed past a filter only the projected document can answer. Both
/// modes that return matches start at four times the records needed, at least 100, and grow fourfold up to the
/// budget; a count (<see cref="CountAsync"/>) reads its source to the end.
/// </summary>
public static class FindFilteredFetch
{
    /// <summary>
    /// The matches among the first <paramref name="budget"/> records, read in pages by offset,
    /// stopping once <paramref name="needed"/> match or the source runs out. For a source whose pages
    /// are stable, so that no record is read twice.
    /// </summary>
    /// <param name="fetchPage">Reads <c>limit</c> records from <c>offset</c>, in the read's order.</param>
    /// <param name="matches">The find's test of one record.</param>
    /// <param name="key">
    /// A record's identity. A record written while the pages are read shifts the next page by one, so
    /// a record seen twice is kept once.
    /// </param>
    /// <param name="needed">The matches the caller can use: its page end, <c>count + skip</c>.</param>
    /// <param name="budget">The most records read in all.</param>
    /// <param name="ct">Ends the filtering of the records read; the fetch takes its own.</param>
    /// <returns>
    /// The matches, in the source's order, and whether the budget ended the read with records left unread.
    /// </returns>
    public static async Task<(List<T> Matches, bool Truncated)> MatchAsync<T>(
        Func<int, int, Task<IReadOnlyList<T>>> fetchPage,
        Func<T, bool> matches,
        Func<T, string?> key,
        long needed,
        int budget,
        CancellationToken ct = default)
    {
        var matched = new List<T>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var read = 0;
        var pageSize = FirstPage(needed, budget);

        while (true)
        {
            var page = await fetchPage(pageSize, read);
            read += page.Count;
            matched.AddRange(page.Until(ct).Where(record => (key(record) is not { } id || seen.Add(id)) && matches(record)));

            if (matched.Count >= needed || page.Count < pageSize)
                return (matched, false);
            if (read >= budget)
                return (matched, true);

            pageSize = Grow(pageSize, budget - read);
        }
    }

    /// <summary>
    /// The matches in one read of the first records, re-read whole at each larger window until
    /// <paramref name="needed"/> match, the source runs out, or the window reaches
    /// <paramref name="budget"/>. For a source that pages by limit only, such as a merge of several
    /// tables, whose later windows need not extend its earlier ones record for record.
    /// </summary>
    /// <param name="fetchFirst">Reads the first <c>limit</c> records, in the read's order.</param>
    /// <param name="matches">The find's test of one record.</param>
    /// <param name="needed">The matches the caller can use: its page end, <c>count + skip</c>.</param>
    /// <param name="budget">The widest window read.</param>
    /// <param name="ct">Ends the filtering of the records read; the fetch takes its own.</param>
    /// <returns>
    /// The matches of the last window, and whether the budget ended the read with records left unread.
    /// </returns>
    public static async Task<(List<T> Matches, bool Truncated)> MatchWindowAsync<T>(
        Func<int, Task<IReadOnlyList<T>>> fetchFirst,
        Func<T, bool> matches,
        long needed,
        int budget,
        CancellationToken ct = default)
    {
        var window = FirstPage(needed, budget);

        while (true)
        {
            var records = await fetchFirst(window);
            var matched = records.Until(ct).Where(matches).ToList();
            if (matched.Count >= needed || records.Count < window || window >= budget)
                return (matched, matched.Count < needed && records.Count >= window);

            window = Grow(window, budget);
        }
    }

    /// <summary>The records one page of a count holds in memory.</summary>
    public const int CountPageSize = 5_000;

    /// <summary>
    /// How many records of a source match, read to its end however many it holds, one page in memory at a time.
    /// Each page starts where the one before ended rather than at an offset, so a late page costs no more than the
    /// first and a record written meanwhile moves no other onto a second page.
    /// </summary>
    /// <remarks>
    /// A source may leave out rows after its limit applied, so a page short of the limit is not the end: only an
    /// empty one is. The oldest millisecond of a page may go on past it, so it is read again with the next.
    /// </remarks>
    /// <param name="fetchNewest">Reads the newest <c>limit</c> records at or before <c>to</c>, all of them when it is null.</param>
    /// <param name="mills">The time the source bounds and orders a record by.</param>
    /// <param name="matches">The find's test of one record.</param>
    /// <param name="to">The upper end of the range, or null for none.</param>
    /// <param name="pageSize">The records a page holds, exceeded only by those of one millisecond.</param>
    /// <exception cref="InvalidOperationException">The source returned a record from after the bound it was given.</exception>
    public static async Task<long> CountAsync<T>(
        Func<DateTime?, int, Task<IReadOnlyList<T>>> fetchNewest,
        Func<T, long> mills,
        Func<T, bool> matches,
        DateTime? to,
        int pageSize = CountPageSize)
    {
        var count = 0L;
        var bound = to;
        var limit = pageSize;

        while (true)
        {
            var page = await fetchNewest(bound, limit);
            if (page.Count == 0)
                return count;

            var oldest = page.Min(mills);
            var newest = page.Max(mills);
            if (newest > bound?.ToMills())
                throw new InvalidOperationException("A page of a count holds a record from after its bound.");

            if (newest > oldest)
            {
                count += page.LongCount(record => mills(record) > oldest && matches(record));
                bound = LastInstantOf(oldest);
                limit = pageSize;
            }
            else if (page.Count < limit)
            {
                count += page.LongCount(matches);
                if (oldest <= RepresentableInstant.EarliestMills)
                    return count;
                bound = LastInstantOf(oldest - 1);
                limit = pageSize;
            }
            else
            {
                limit *= 2;
            }
        }
    }

    /// <summary>
    /// The last instant of a millisecond at the store's precision, a microsecond: a stored time can carry more than
    /// the whole millisecond it is served as.
    /// </summary>
    public static DateTime LastInstantOf(long mills) => mills.ToUtcDateTime() + MillisecondRest;

    /// <summary>From a whole millisecond to its last microsecond.</summary>
    public static readonly TimeSpan MillisecondRest =
        TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - TimeSpan.TicksPerMicrosecond);

    private static int FirstPage(long needed, int budget) => (int)Math.Min(Math.Max(needed * 4, 100), budget);

    private static int Grow(int size, int limit) => (int)Math.Min((long)size * 4, limit);
}
