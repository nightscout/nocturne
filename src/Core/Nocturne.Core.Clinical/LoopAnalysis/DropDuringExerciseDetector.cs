using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.DropDuringExercise"/>: the largest drop within
/// <see cref="DropWithinMs"/> during an exercise interval (<see cref="LoopAnalysisMaskSources.Exercise"/>)
/// or the <see cref="AfterMs"/> after it, when more than <see cref="DropMgdl"/>. An interval that
/// starts during a low or within <see cref="AfterLowMs"/> after one is skipped: it is set to stop the
/// loop dosing for the carbs that treat the low, not for exercise. The skip is decided for each
/// interval as recorded, and the intervals left are then merged, so one set for a low does not hide
/// a workout it overlaps. Each records the drop, how long it took and the IOB at its start, the
/// series Meals and events reads (<see cref="EventSeries.IobAt"/>).
/// </summary>
/// <remarks>
/// <para>
/// An interval is checked only when the analysed time holds all of its time in the range, the hour
/// after included (<see cref="Sessions"/>): a filter that removes part of it could hide its drop, so
/// not finding one there says nothing. The rule is not checked when no interval in the range is.
/// </para>
/// <para>
/// The breakdown is the share with more than <see cref="IobUnits"/> on board, of those whose IOB is
/// known, when that is known for at least half; by time of day otherwise.
/// </para>
/// </remarks>
public static class DropDuringExerciseDetector
{
    public const double DropMgdl = 50;

    public const long DropWithinMs = LocalSlotBinning.HourMs;

    /// <summary>Exercise lowers glucose for a while after it ends.</summary>
    public const long AfterMs = LocalSlotBinning.HourMs;

    public const long AfterLowMs = 30 * LocalSlotBinning.MinuteMs;

    public const double IobUnits = 2;

    internal static Detection Detect(RecurringEventsContext c)
    {
        var (checkedSessions, notChecked) = Sessions(c);
        var found = new List<Found>();
        var starts = new HashSet<long>();
        foreach (var exercise in IntervalSet.Of(checkedSessions).Intervals)
        {
            if (LargestDrop([.. c.ReadingsBetween(exercise.Start, exercise.End + AfterMs)]) is not { } drop
                || drop.From.Mgdl - drop.To.Mgdl <= DropMgdl
                || !c.Counts(drop.From.Mills)
                || !starts.Add(drop.From.Mills))
                continue;

            var occurrence = c.Occurrence(drop.From.Mills);
            occurrence.SetStart(drop.From);
            occurrence.Drop = OccurrenceGlucose.Change(drop.To, drop.From);
            occurrence.Minutes = SlotSummary.Round((drop.To.Mills - drop.From.Mills) / (double)LocalSlotBinning.MinuteMs);
            occurrence.Iob = c.IobAt(drop.From.Mills) is { } iob ? SlotSummary.Round(iob) : null;
            found.Add(new Found(drop.From.Mills, occurrence));
        }

        var known = found.Where(f => f.Occurrence.Iob is not null).ToList();
        var breakdown = known.Count > 0 && known.Count * 2 >= found.Count
            ? RecurringEventBreakdowns.Single(RecurringEventBreakdownKind.IobAbove, known.Count(f => f.Occurrence.Iob > IobUnits), known.Count)
            : RecurringEventBreakdowns.TimeOfDay(c, found);
        return new Detection(found, breakdown, new ExerciseSessions(checkedSessions.Count, notChecked));
    }

    /// <summary>
    /// The exercise intervals in the range the rule checks, as recorded, and how many more it does not.
    /// An interval is in the range when its time and the <see cref="AfterMs"/> after it, clipped to
    /// <c>[From, To)</c>, is not empty. It is checked when the analysed time holds all of that clipped
    /// time. One that starts during a low or within <see cref="AfterLowMs"/> after one is neither.
    /// </summary>
    private static (List<MillsInterval> Checked, int NotChecked) Sessions(RecurringEventsContext c)
    {
        var checkedSessions = new List<MillsInterval>();
        var notChecked = 0;
        foreach (var exercise in c.Exercise)
        {
            if (c.Lows.Any(l => exercise.Start >= l.Start && exercise.Start <= l.End + AfterLowMs))
                continue;
            var from = Math.Max(exercise.Start, c.From);
            var to = Math.Min(exercise.End + AfterMs, c.To);
            if (to <= from)
                continue;
            if (c.Mask.Analysed.Covers(from, to))
                checkedSessions.Add(exercise);
            else
                notChecked++;
        }
        return (checkedSessions, notChecked);
    }

    /// <summary>The pair of readings at most <see cref="DropWithinMs"/> apart with the largest fall; of equals a stand-in before a measured one, then the earliest.</summary>
    private static (GlucoseSample From, GlucoseSample To)? LargestDrop(List<GlucoseSample> readings)
    {
        (GlucoseSample From, GlucoseSample To)? best = null;
        double largest = 0;
        for (var i = 0; i < readings.Count; i++)
        {
            for (var j = i + 1; j < readings.Count && readings[j].Mills - readings[i].Mills <= DropWithinMs; j++)
            {
                var fall = readings[i].Mgdl - readings[j].Mgdl;
                if (fall > largest || (fall > 0 && fall == largest && best is { } held && WinsTie((readings[i], readings[j]), held)))
                {
                    largest = fall;
                    best = (readings[i], readings[j]);
                }
            }
        }
        return best;

        static bool WinsTie((GlucoseSample From, GlucoseSample To) pair, (GlucoseSample From, GlucoseSample To) held) =>
            Wins(pair, held) && !Wins(held, pair);

        static bool Wins((GlucoseSample From, GlucoseSample To) a, (GlucoseSample From, GlucoseSample To) b) =>
            a.From.OutsideSensorRange.WinsTieOver(b.From.OutsideSensorRange) || a.To.OutsideSensorRange.WinsTieOver(b.To.OutsideSensorRange);
    }
}
