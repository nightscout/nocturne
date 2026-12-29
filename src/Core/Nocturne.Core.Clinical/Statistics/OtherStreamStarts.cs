using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// Where the other streams of temp basals end a record with no end of its own, by the rule on
/// <see cref="StatisticsService.ClipOverlappingTempBasals"/>.
/// </summary>
/// <remarks>
/// Past the tolerance every stream ends the record at its next start, so one search over the starts of all of them
/// answers that. Only the starts within the tolerance are looked at one by one, in one array, so the time does not grow
/// with streams times records.
/// </remarks>
internal sealed class OtherStreamStarts
{
    private static readonly long Tolerance = (long)StatisticsService.MirrorSkewTolerance.TotalMilliseconds;

    private readonly List<Start> _starts = [];

    /// <param name="rankedStreams">The streams, the winning one first, each ordered by start and none empty.</param>
    public OtherStreamStarts(IReadOnlyList<List<TempBasal>> rankedStreams)
    {
        for (var rank = 0; rank < rankedStreams.Count; rank++)
            AddStartsOf(rankedStreams[rank], rank);
        _starts.Sort(static (a, b) => a.Mills.CompareTo(b.Mills));
    }

    /// <param name="rank">The place of the record's own stream.</param>
    /// <param name="startMills">Where the record starts.</param>
    /// <param name="previousMills">Where the last temp of its stream before it starts, a cancel not counted; null when there is none.</param>
    public long OpenEndBound(int rank, long startMills, long? previousMills)
    {
        var bound = startMills + (long)TempBasal.MaxDuration.TotalMilliseconds;
        for (var i = SortedSearch.FirstEndingAfter(_starts, startMills - Tolerance - 1, static s => s.Mills); i < _starts.Count; i++)
        {
            var other = _starts[i];
            if (other.Mills > startMills + Tolerance)
                return Math.Min(bound, other.Mills);
            if (other.Rank >= rank && other.StreamStart <= startMills)
                continue;

            if (other.Mills > startMills)
            {
                // A stream whose record before this one lies within the tolerance is answered from that record.
                if (other.PreviousStart < startMills - Tolerance)
                    bound = Math.Min(bound, other.AsCopy);
            }
            else if (other.NextStart > startMills)
            {
                bound = Math.Min(bound, IsCopy(other, startMills, previousMills) ? other.AsCopyBefore : other.NextAsCopy);
            }
        }

        return bound;
    }

    private static bool IsCopy(Start before, long startMills, long? previousMills)
    {
        var skew = startMills - before.Mills;
        return before.End > startMills
            && skew < before.NextStart - startMills
            && (previousMills is not { } previous || skew < before.Mills - previous);
    }

    private void AddStartsOf(List<TempBasal> stream, int rank)
    {
        // A start no source recorded ends no temp of another stream, unless the stream has nothing else.
        var temps = stream.Exists(t => t.ContinuesABolus) && stream.Exists(t => !t.ContinuesABolus)
            ? stream.FindAll(t => !t.ContinuesABolus)
            : stream;
        var next = (Mills: long.MaxValue, AsCopy: long.MaxValue);
        var added = _starts.Count;
        for (var i = temps.Count - 1; i >= 0; i--)
        {
            // The last record at one start is the one that runs from it.
            var temp = temps[i];
            if (temp.StartMills == next.Mills)
                continue;
            var end = temp.EndMills ?? long.MaxValue;
            var isKnown = temp.DeliveredRate() is not null;
            var runsTo = Math.Min(end, next.Mills);
            var start = new Start(
                temp.StartMills, rank, temps[0].StartMills, long.MinValue, next.Mills, end,
                AsCopy: isKnown ? temp.StartMills : runsTo, AsCopyBefore: isKnown ? next.Mills : runsTo, NextAsCopy: next.AsCopy);
            if (_starts.Count > added)
                _starts[^1] = _starts[^1] with { PreviousStart = temp.StartMills };
            _starts.Add(start);
            next = (start.Mills, start.AsCopy);
        }
    }

    /// <summary>The records of one stream that start at one instant.</summary>
    /// <param name="StreamStart">The first start of the stream.</param>
    /// <param name="PreviousStart">The start before this one in the stream, or <see cref="long.MinValue"/>.</param>
    /// <param name="NextStart">The start after this one in the stream, or <see cref="long.MaxValue"/>.</param>
    /// <param name="End">The recorded end, or <see cref="long.MaxValue"/>.</param>
    /// <param name="AsCopy">Where it ends a temp that starts within the tolerance before it.</param>
    /// <param name="AsCopyBefore">Where it ends a temp that starts after it and is the same one.</param>
    /// <param name="NextAsCopy"><paramref name="AsCopy"/> of the start after this one.</param>
    private readonly record struct Start(
        long Mills, int Rank, long StreamStart, long PreviousStart, long NextStart, long End,
        long AsCopy, long AsCopyBefore, long NextAsCopy);
}
