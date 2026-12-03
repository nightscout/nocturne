using Nocturne.Core.Models.LoopAnalysis;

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
/// The rule is not checked when an active mask removes part of an exercise interval
/// (<see cref="RecurringEventsContext.ExerciseMasked"/>): a drop dated in it could not count.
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
        var found = new List<Found>();
        var starts = new HashSet<long>();
        var exercised = IntervalSet.Of(c.Exercise.Where(e => !c.Lows.Any(l => e.Start >= l.Start && e.Start <= l.End + AfterLowMs)));
        foreach (var exercise in exercised.Intervals)
        {
            if (LargestDrop([.. c.ReadingsBetween(exercise.Start, exercise.End + AfterMs)]) is not { } drop
                || drop.From.Mgdl - drop.To.Mgdl <= DropMgdl
                || !c.Counts(drop.From.Mills)
                || !starts.Add(drop.From.Mills))
                continue;

            var occurrence = c.Occurrence(drop.From.Mills);
            occurrence.StartGlucose = SlotSummary.Round(drop.From.Mgdl);
            occurrence.Drop = SlotSummary.Round(drop.From.Mgdl - drop.To.Mgdl);
            occurrence.Minutes = SlotSummary.Round((drop.To.Mills - drop.From.Mills) / (double)LocalSlotBinning.MinuteMs);
            occurrence.Iob = c.IobAt(drop.From.Mills) is { } iob ? SlotSummary.Round(iob) : null;
            found.Add(new Found(drop.From.Mills, occurrence));
        }

        var known = found.Where(f => f.Occurrence.Iob is not null).ToList();
        var breakdown = known.Count > 0 && known.Count * 2 >= found.Count
            ? RecurringEventBreakdowns.Single(RecurringEventBreakdownKind.IobAbove, known.Count(f => f.Occurrence.Iob > IobUnits), known.Count)
            : RecurringEventBreakdowns.TimeOfDay(c, found);
        return new Detection(found, breakdown);
    }

    /// <summary>The pair of readings at most <see cref="DropWithinMs"/> apart with the largest fall; the earliest of equals.</summary>
    private static (GlucoseSample From, GlucoseSample To)? LargestDrop(List<GlucoseSample> readings)
    {
        (GlucoseSample From, GlucoseSample To)? best = null;
        double largest = 0;
        for (var i = 0; i < readings.Count; i++)
        {
            for (var j = i + 1; j < readings.Count && readings[j].Mills - readings[i].Mills <= DropWithinMs; j++)
            {
                var fall = readings[i].Mgdl - readings[j].Mgdl;
                if (fall > largest)
                {
                    largest = fall;
                    best = (readings[i], readings[j]);
                }
            }
        }
        return best;
    }
}
