namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// The set <see cref="IntervalSet"/> holds, for a caller that adds to it many times: adding a few intervals does
/// not build the whole set again.
/// </summary>
internal sealed class GrowingIntervals
{
    /// <summary>Up to this many intervals are put in one by one; more are merged with one pass over the set.</summary>
    private const int InsertedOneByOne = 4;

    private List<MillsInterval> _intervals = [];

    /// <param name="ascending">Ordered by start; empty and inverted intervals are ignored.</param>
    public void Add(IReadOnlyList<MillsInterval> ascending)
    {
        if (ascending.Count <= InsertedOneByOne)
        {
            foreach (var (start, end) in ascending)
                Add(start, end);
            return;
        }

        var merged = new List<MillsInterval>(_intervals.Count + ascending.Count);
        int i = 0, j = 0;
        while (i < _intervals.Count || j < ascending.Count)
        {
            var next = j == ascending.Count || i < _intervals.Count && _intervals[i].Start <= ascending[j].Start
                ? _intervals[i++]
                : ascending[j++];
            if (next.End <= next.Start)
                continue;
            if (merged.Count > 0 && next.Start <= merged[^1].End)
                merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, next.End) };
            else
                merged.Add(next);
        }

        _intervals = merged;
    }

    public void Add(long start, long end)
    {
        if (end <= start)
            return;

        // An interval that only touches the new one joins it.
        var first = SortedSearch.FirstEndingAfter(_intervals, start - 1, static i => i.End);
        var after = first;
        while (after < _intervals.Count && _intervals[after].Start <= end)
        {
            start = Math.Min(start, _intervals[after].Start);
            end = Math.Max(end, _intervals[after].End);
            after++;
        }

        if (after == first)
        {
            _intervals.Insert(first, new MillsInterval(start, end));
            return;
        }

        _intervals[first] = new MillsInterval(start, end);
        _intervals.RemoveRange(first + 1, after - first - 1);
    }

    /// <inheritdoc cref="IntervalSet.ForEachGap"/>
    public void ForEachGap(long start, long end, Action<long, long> piece)
    {
        var cursor = start;
        for (var i = SortedSearch.FirstEndingAfter(_intervals, start, static i => i.End);
             i < _intervals.Count && _intervals[i].Start < end;
             i++)
        {
            if (_intervals[i].Start > cursor)
                piece(cursor, _intervals[i].Start);
            cursor = Math.Max(cursor, _intervals[i].End);
        }

        if (cursor < end)
            piece(cursor, end);
    }
}
