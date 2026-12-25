using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Utilities;

public static class DateChunker
{
    public static IEnumerable<(DateTime From, DateTime To)> Chunk(
        DateTime from, DateTime to, TimeSpan chunkSize)
    {
        var current = from;
        while (current < to)
        {
            var chunkEnd = current + chunkSize;
            chunkEnd = TimeBounds.Earlier(chunkEnd, to);
            yield return (current, chunkEnd);
            current = chunkEnd;
        }

        // Edge case: from == to
        if (from == to)
            yield return (from, to);
    }

    /// <summary>
    ///     <see cref="Chunk"/> from the end of the range back, so the first chunk holds the newest
    ///     <paramref name="chunkSize"/> and only the last one can be shorter.
    /// </summary>
    public static IEnumerable<(DateTime From, DateTime To)> ChunkNewestFirst(
        DateTime from, DateTime to, TimeSpan chunkSize)
    {
        var current = to;
        while (current > from)
        {
            var chunkStart = current - from > chunkSize ? current - chunkSize : from;
            yield return (chunkStart, current);
            current = chunkStart;
        }

        if (from == to)
            yield return (from, to);
    }
}
