using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// Lays the extended boluses a pump gives beside its basal (<see cref="TempBasal.ExtendedBolusRate"/>) over the basal
/// it delivered, so neither the loop's temp basals nor the bolus lose insulin where both ran.
/// </summary>
/// <remarks>
/// Over a temp basal of known rate the two are one piece of the bolus, at both rates. Over a temp basal of unknown rate,
/// and where no record says what the basal was, the piece has the rate of the bolus record, which is the schedule plus
/// the bolus. A suspended pump gives no bolus either. An extended bolus also reported as the temp basal that
/// delivered it is the same insulin, so the temp basal stands and the bolus adds nothing. A pump gives one
/// extended bolus at a time, so of two that overlap the later ends the earlier.
/// <para>
/// One whose insulin a <see cref="Bolus"/> of another source counts (<see cref="TempBasal.CountedByBolus"/>) only says what
/// was scheduled, so it fills the time no other piece covers. The temp basal that delivered the bolus still stands for it.
/// </para>
/// <para>
/// The piece of both keeps the scheduled rate of the temp basal and names it (<see cref="TempBasal.Beside"/>), since its
/// basal part is measured and owned by that one.
/// </para>
/// </remarks>
internal static class ExtendedBolusOverlay
{
    /// <param name="pieces">The delivered pieces of every other record: non-overlapping, each with an end.</param>
    /// <param name="boluses">The extended boluses, in any order.</param>
    /// <param name="untilMills">Where a bolus still running stops.</param>
    public static List<TempBasal> Over(List<TempBasal> pieces, List<TempBasal> boluses, long untilMills)
    {
        var counted = boluses.Where(b => b.CountedByBolus is not null).OrderBy(b => b.StartMills).ToList();
        if (counted.Count > 0)
        {
            var all = Over(pieces, [.. boluses.Where(b => b.CountedByBolus is null)], untilMills);
            var filled = IntervalSet.Of(all.Select(p => new MillsInterval(p.StartMills, p.EndMills!.Value)));
            foreach (var bolus in counted)
            {
                var end = Math.Min(bolus.EndMills ?? untilMills, untilMills);
                filled.ForEachGap(bolus.StartMills, end, (from, to) => all.Add(bolus.WithSpan(from, to)));
                filled = filled.Union(IntervalSet.Of([new MillsInterval(bolus.StartMills, end)]));
            }

            return [.. all.OrderBy(tb => tb.StartMills)];
        }

        var alsoTemps = pieces.Where(p => p.Origin == TempBasalOrigin.ExtendedBolus || p.CountedByBolus is not null).Select(p => p.RecordStartMills).ToList();
        var running = RunsOf([.. boluses.Where(b => !alsoTemps.Any(start => IsCopy(start, b.RecordStartMills)))], untilMills);
        var result = new List<TempBasal>(pieces.Count + running.Count);
        var stands = new List<MillsInterval>();
        var under = new List<TempBasal>();
        foreach (var piece in pieces)
        {
            if (piece.Origin is TempBasalOrigin.ExtendedBolus or TempBasalOrigin.Suspended)
            {
                stands.Add(new MillsInterval(piece.StartMills, piece.EndMills!.Value));
                result.Add(piece);
            }
            else
            {
                under.Add(piece);
            }
        }

        var excluded = IntervalSet.Of(stands);
        var given = new List<(TempBasal Bolus, MillsInterval Span)>();
        foreach (var (bolus, start, end) in running)
            excluded.ForEachGap(start, end, (from, to) => given.Add((bolus, new MillsInterval(from, to))));

        var covered = IntervalSet.Of(given.Select(g => g.Span));
        foreach (var piece in under)
            covered.ForEachGap(piece.StartMills, piece.EndMills!.Value, (from, to) => result.Add(piece.WithSpan(from, to)));

        foreach (var (bolus, span) in given)
        {
            var cursor = span.Start;
            for (var i = SortedSearch.FirstEndingAfter(under, span.Start, static p => p.EndMills!.Value);
                i < under.Count && under[i].StartMills < span.End;
                i++)
            {
                if (under[i].DeliveredRate() is not { } rate)
                    continue;

                var from = Math.Max(under[i].StartMills, span.Start);
                var to = Math.Min(under[i].EndMills!.Value, span.End);
                if (to <= from)
                    continue;
                if (from > cursor)
                    result.Add(bolus.WithSpan(cursor, from));

                var both = bolus.WithSpan(from, to);
                both.Rate = rate + bolus.ExtendedBolusRate;
                both.ScheduledRate = under[i].ScheduledRate ?? (under[i].Origin == TempBasalOrigin.Scheduled ? rate : null);
                both.Beside = new TempBasalBeside(under[i], both.ScheduledRate is not null || bolus.ScheduledRate is not null);
                result.Add(both);
                cursor = to;
            }

            if (cursor < span.End)
                result.Add(bolus.WithSpan(cursor, span.End));
        }

        return [.. result.OrderBy(tb => tb.StartMills)];
    }

    internal static bool IsCopy(long start, long other) =>
        Math.Abs(start - other) <= StatisticsService.MirrorSkewTolerance.TotalMilliseconds;

    /// <summary>When each bolus ran, none overlapping another. Of the copies two streams hold of one, the first counts.</summary>
    private static List<(TempBasal Bolus, long Start, long End)> RunsOf(List<TempBasal> boluses, long untilMills)
    {
        var sorted = boluses
            .OrderBy(b => b.RecordStartMills)
            .ThenBy(b => b.StartMills)
            .ThenBy(StatisticsService.TempBasalStreamKey, StringComparer.Ordinal)
            .ThenBy(b => b.Id)
            .ToList();
        for (var i = sorted.Count - 1; i > 0; i--)
        {
            for (var j = i - 1; j >= 0 && IsCopy(sorted[j].RecordStartMills, sorted[i].RecordStartMills); j--)
            {
                if (sorted[j].Id == sorted[i].Id
                    || StatisticsService.TempBasalStreamKey(sorted[j]) == StatisticsService.TempBasalStreamKey(sorted[i]))
                    continue;
                sorted.RemoveAt(i);
                break;
            }
        }

        var runs = new List<(TempBasal, long, long)>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var end = sorted[i].EndMills ?? untilMills;
            if (i + 1 < sorted.Count)
                end = Math.Min(end, sorted[i + 1].StartMills);
            if (end > sorted[i].StartMills)
                runs.Add((sorted[i], sorted[i].StartMills, end));
        }

        return runs;
    }
}
