using System.Collections.Concurrent;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// A stretch of past time that a caller reads as of many instants, one after another, as an alert replay does. While one
/// is open, a repository read that asks for a part of the stretch answers from rows it loaded once, so the number of
/// reads does not follow the number of instants.
/// </summary>
/// <remarks>
/// <para>
/// The code above the repositories is the same with and without a window, and so is every answer: only a read whose
/// answer the loaded rows decide goes through here, and any other runs its own query. A read that names no instant
/// ("the newest") is one of the others.
/// </para>
/// <para>
/// The window flows with the async call it is opened in, and what it holds is kept per repository instance, so a
/// repository of another scope, which can read as another tenant or reader, never shares it. A load that fails is not
/// kept: the read that asked for it fails, and the next one loads again. A write made while it is open is not seen by
/// the reads after it.
/// </para>
/// </remarks>
public sealed class HistoryReadWindow : IDisposable
{
    private static readonly AsyncLocal<HistoryReadWindow?> Ambient = new();

    private readonly ConcurrentDictionary<(object Reader, string What), object> _timelines = new();
    private readonly ConcurrentDictionary<(object Reader, object What), Lazy<Task>> _answers = new();
    private readonly HistoryReadWindow? _outer;

    private HistoryReadWindow(DateTime from, DateTime to)
    {
        (From, To) = (Stored(from), Stored(to));
        _outer = Ambient.Value;
        Ambient.Value = this;
    }

    /// <summary>The first instant that is read as of.</summary>
    public DateTime From { get; }

    /// <summary>The last instant that is read as of.</summary>
    public DateTime To { get; }

    /// <summary>The start of the time whose spans are held.</summary>
    internal DateTime HeldFrom => From - Behind;

    /// <summary>The end of the time whose spans are held.</summary>
    internal DateTime HeldTo => To + Ahead;

    public static HistoryReadWindow? Current => Ambient.Value;

    public static HistoryReadWindow Open(DateTime from, DateTime to) => new(from, to);

    public void Dispose() => Ambient.Value = _outer;

    /// <summary>What <paramref name="load"/> returns, loaded once while a window is open, and each time without one.</summary>
    public static Task<T> HeldAsync<T>(object reader, object what, Func<Task<T>> load) =>
        Current is { } window ? window.OnceAsync(reader, what, load) : load();

    /// <summary>
    /// A read whose answer moves only at the instants of <paramref name="changes"/>: what <paramref name="read"/>
    /// returned for an earlier instant with none of them between the two. Callers share the answer, so none may change it.
    /// </summary>
    /// <param name="reader">The repository.</param>
    /// <param name="what">The read, with every argument of it but <paramref name="at"/>.</param>
    /// <param name="at">The instants the read is given.</param>
    /// <param name="changes">Every instant in a range where a row the read could see starts, ends or otherwise moves the answer.</param>
    /// <param name="read">The query.</param>
    public static async Task<T> BetweenChangesAsync<T>(
        object reader, object what, DateTime[] at, Func<DateTime, DateTime, Task<List<DateTime>>> changes, Func<Task<T>> read)
    {
        if (Current is not { } window || Array.Exists(at, instant => !Holds(instant)))
            return await read();

        var instants = await window.OnceAsync(reader, (what, "changes"), async () =>
            (await changes(window.HeldFrom, window.HeldTo)).Order().ToArray());
        var place = string.Join(':', at.Select(instant => PlaceAmong(instants, instant)));
        return await window.OnceAsync(reader, (what, place), read);
    }

    /// <summary>
    /// The read of <paramref name="limit"/> rows from <paramref name="offset"/> in [<paramref name="from"/>,
    /// <paramref name="to"/>], from the rows of <paramref name="what"/> held so far, which grow to what is asked for.
    /// Null when no window is open, or when the rows cannot answer it: a read with no end, or one of the oldest rows of all.
    /// </summary>
    /// <param name="reader">The repository.</param>
    /// <param name="what">The rows: every filter of the read but its time, order and page.</param>
    /// <param name="page">The time, order and page asked for. Its order is by time, then id.</param>
    /// <param name="at">The time of a row.</param>
    /// <param name="read">Reads a page of the rows in the order asked for.</param>
    internal static async Task<List<TRow>?> PageAsync<TRow>(
        object reader, string what, TimePage page, Func<TRow, DateTime> at, Func<TimePage, Task<List<TRow>>> read)
    {
        if (Current is not { } window
            || page.To is not { } to || to > window.HeldTo
            || (page.From is null && !page.Descending))
        {
            return null;
        }

        var timeline = (Timeline<TRow>)window._timelines.GetOrAdd(
            (reader, what), _ => new Timeline<TRow>(window.To, at, read));
        return await timeline.ReadAsync(page.From, to, page.Limit, page.Offset, page.Descending);
    }

    /// <summary>
    /// How far past the window a read may still end: one looks a day ahead for the end of a suspension, and one for the
    /// next change of the target range.
    /// </summary>
    private static readonly TimeSpan Ahead = TimeSpan.FromDays(2);

    /// <summary>Whether a window is open that holds the spans at <paramref name="instant"/>.</summary>
    internal static bool Holds(DateTime instant) =>
        Current is { } window && instant >= window.HeldFrom && instant <= window.HeldTo;

    /// <summary>
    /// How far before the window the spans are held: a reservoir level is looked for up to 14 days back, and the
    /// basal since then with what was already running.
    /// </summary>
    private static readonly TimeSpan Behind = TimeSpan.FromDays(17);

    private async Task<T> OnceAsync<T>(object reader, object what, Func<Task<T>> load)
    {
        var key = (reader, what);
        var held = _answers.GetOrAdd(key, _ => new Lazy<Task>(load));
        try
        {
            return await (Task<T>)held.Value;
        }
        catch
        {
            _answers.TryRemove(new KeyValuePair<(object, object), Lazy<Task>>(key, held));
            throw;
        }
    }

    /// <summary>
    /// Where <paramref name="at"/>, cut to the microsecond a stored time has, lies among <paramref name="instants"/>:
    /// a different place on an instant than before or after it, since a bound may or may not include it.
    /// </summary>
    private static int PlaceAmong(DateTime[] instants, DateTime at)
    {
        var found = Array.BinarySearch(instants, Stored(at));
        if (found < 0)
            return 2 * ~found;
        while (found > 0 && instants[found - 1] == instants[found])
            found--;
        return 2 * found + 1;
    }

    /// <summary><paramref name="at"/> cut to the microsecond, as a query cuts the instants it is given.</summary>
    internal static DateTime Stored(DateTime at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));

    /// <summary>The time, order and page of a read; a null bound is open.</summary>
    internal readonly record struct TimePage(DateTime? From, DateTime? To, int Limit, int Offset, bool Descending);

    /// <summary>The rows of one read in one unbroken range of time, oldest first.</summary>
    private sealed class Timeline<TRow>(DateTime until, Func<TRow, DateTime> at, Func<TimePage, Task<List<TRow>>> read)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private List<TRow> _rows = [];
        private DateTime? _from;
        private DateTime _to;
        private (DateTime Before, int Count, List<TRow> Rows)? _older;

        public async Task<List<TRow>> ReadAsync(DateTime? from, DateTime to, int limit, int offset, bool descending)
        {
            await _gate.WaitAsync();
            try
            {
                var start = Stored(from ?? to);
                if (_from is null)
                {
                    _to = to > until ? to : until;
                    _rows = await RangeAsync(start, _to);
                    _from = start;
                }
                else if (start < _from)
                {
                    _rows = [.. await RangeAsync(start, _from.Value.AddMicroseconds(-1)), .. _rows];
                    _from = start;
                }
                if (to > _to)
                {
                    _rows = [.. _rows, .. await RangeAsync(Stored(_to).AddMicroseconds(1), to)];
                    _to = to;
                }

                var end = FirstWhere(row => at(row) > to);
                if (from is not null)
                {
                    var first = FirstWhere(row => at(row) >= start);
                    return Page(_rows, first, end, limit, offset, descending);
                }

                var wanted = (int)Math.Min((long)offset + limit, int.MaxValue);
                if (end >= wanted)
                    return Page(_rows, 0, end, limit, offset, descending);

                // The newest rows of all by `to` go back past what is held.
                if (_older is not { } older || older.Before != _from || older.Count < wanted)
                {
                    var newestFirst = await read(new TimePage(null, _from.Value.AddMicroseconds(-1), wanted, 0, Descending: true));
                    newestFirst.Reverse();
                    _older = older = (_from.Value, wanted, newestFirst);
                }
                List<TRow> all = [.. older.Rows, .. _rows[..end]];
                return Page(all, 0, all.Count, limit, offset, descending);
            }
            finally
            {
                _gate.Release();
            }
        }

        private Task<List<TRow>> RangeAsync(DateTime from, DateTime to) =>
            read(new TimePage(from, to, int.MaxValue, 0, Descending: false));

        private static List<TRow> Page(List<TRow> rows, int first, int end, int limit, int offset, bool descending)
        {
            var count = (int)Math.Clamp((long)end - first - offset, 0, limit);
            if (!descending)
                return rows.GetRange(count == 0 ? 0 : first + offset, count);
            var page = rows.GetRange(count == 0 ? 0 : end - offset - count, count);
            page.Reverse();
            return page;
        }

        /// <summary>The index of the first row <paramref name="met"/> holds for, which holds for every row after it.</summary>
        private int FirstWhere(Func<TRow, bool> met)
        {
            var (low, high) = (0, _rows.Count);
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (met(_rows[middle]))
                    high = middle;
                else
                    low = middle + 1;
            }
            return low;
        }
    }
}
