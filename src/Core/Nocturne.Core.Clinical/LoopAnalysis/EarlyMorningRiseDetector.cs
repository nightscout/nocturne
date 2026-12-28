using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.EarlyMorningRise"/>: on each local night, glucose rises more than
/// <see cref="RiseMgdl"/> from local <see cref="FromHour"/> to <see cref="ToHour"/> with no low from
/// midnight, from a reading no lower than <see cref="RecurringEventsCalculator.LowMgdl"/>: a reading
/// below it too briefly to make a low is still a recovery, not this climb. The window ends early at the first carb entry, manual bolus or fast unannounced rise
/// (<see cref="IsFast"/>) from <see cref="CutoffFromHour"/>, since after a meal a rise is the meal's.
/// A slower unannounced rise does not end it: the climb this rule looks for is one. A night is skipped when its
/// window is shorter than <see cref="MinimumWindowMs"/> or its analysed readings are fewer than
/// <see cref="MinimumReadingShare"/> of those the sensor's cadence gives it.
/// </summary>
/// <remarks>
/// The rise is the largest climb from a running minimum: from the last lowest reading before it, so
/// a flat floor does not move its start back. The breakdown is the median start to the nearest
/// <see cref="StartRoundingMinutes"/>, and the share of the nights checked that had one.
/// </remarks>
public static class EarlyMorningRiseDetector
{
    public const int FromHour = 3;

    public const int ToHour = 8;

    /// <summary>A late snack or bolus this early still acts at <see cref="FromHour"/>.</summary>
    public const int CutoffFromHour = 1;

    public const double RiseMgdl = 50;

    /// <summary>
    /// How much an unannounced rise climbs within <see cref="FastRiseWithinMs"/> to end the window: the
    /// rate Trio reads as a meal, 1.5 mg/dL a minute. A dawn climb is slower.
    /// </summary>
    public const double FastRiseMgdl = 45;

    public const long FastRiseWithinMs = 30 * LocalSlotBinning.MinuteMs;

    public const long MinimumWindowMs = 2 * LocalSlotBinning.HourMs;

    public const double MinimumReadingShare = 0.6;

    public const int StartRoundingMinutes = 15;

    internal static Detection Detect(RecurringEventsContext c)
    {
        var found = new List<Found>();
        var nights = 0;
        var (firstDay, starts) = LocalSlotBinning.DayStarts(c.From, c.To, c.Zone);
        var cadenceMs = c.CadenceMinutes * LocalSlotBinning.MinuteMs;
        for (var d = 0; d < starts.Length - 1; d++)
        {
            var day = firstDay.AddDays(d);
            var from = LocalSlotBinning.LocalInstantMills(day, FromHour, c.Zone);
            var to = LocalSlotBinning.LocalInstantMills(day, ToHour, c.Zone);
            if (from < c.From)
                continue;
            var end = c.FirstCarbsBolusOrRise(LocalSlotBinning.LocalInstantMills(day, CutoffFromHour, c.Zone), to, rise => IsFast(c, rise)) ?? to;
            if (end - from < MinimumWindowMs || end > Math.Min(c.To, c.Now))
                continue;
            var readings = c.ReadingsBetween(from, end).Where(r => c.Mask.Glucose.Contains(r.Mills)).ToList();
            if (readings.Count < MinimumReadingShare * (end - from) / cadenceMs)
                continue;
            nights++;

            var midnight = starts[d];
            if (c.Lows.Any(l => l.Start <= end && l.End > midnight))
                continue;

            var lowest = readings[0];
            var rise = 0.0;
            var riseFrom = lowest;
            GlucoseSample peak = lowest;
            foreach (var reading in readings)
            {
                if (reading.Mgdl <= lowest.Mgdl)
                    lowest = reading;
                var climb = reading.Mgdl - lowest.Mgdl;
                if (climb > rise || (climb == rise && rise > 0 && reading.OutsideSensorRange.WinsTieOver(peak.OutsideSensorRange)))
                {
                    rise = climb;
                    riseFrom = lowest;
                    peak = reading;
                }
            }
            if (rise <= RiseMgdl || riseFrom.Mgdl < RecurringEventsCalculator.LowMgdl || !c.Counts(riseFrom.Mills))
                continue;

            var occurrence = c.Occurrence(riseFrom.Mills);
            occurrence.SetStart(riseFrom);
            occurrence.SetPeak(peak);
            occurrence.Rise = OccurrenceGlucose.Change(riseFrom, peak);
            found.Add(new Found(riseFrom.Mills, occurrence));
        }

        var minutes = found.Select(f => c.MinuteOfDay(f.Mills)).Order().ToList();
        var median = minutes.Count > 0 ? minutes[minutes.Count / 2] : 0;
        var rounded = (median + StartRoundingMinutes / 2) / StartRoundingMinutes * StartRoundingMinutes % (24 * 60);
        return new Detection(
            found,
            RecurringEventBreakdowns.Single(RecurringEventBreakdownKind.MedianStart, found.Count, nights, b => b.MinuteOfDay = rounded));
    }

    /// <summary>
    /// Whether the unannounced rise at <paramref name="rise"/> climbs at least <see cref="FastRiseMgdl"/>
    /// within <see cref="FastRiseWithinMs"/> anywhere in its first <see cref="UnannouncedRises.RiseWindowMs"/>.
    /// The anchor is the last reading near the floor, which can come some minutes before the climb shows.
    /// </summary>
    private static bool IsFast(RecurringEventsContext c, long rise)
    {
        var readings = c.ReadingsBetween(rise, rise + UnannouncedRises.RiseWindowMs).ToList();
        for (var j = 1; j < readings.Count; j++)
            for (var i = j - 1; i >= 0 && readings[j].Mills - readings[i].Mills <= FastRiseWithinMs; i--)
                if (readings[j].Mgdl - readings[i].Mgdl >= FastRiseMgdl)
                    return true;
        return false;
    }
}
