using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Oref.Models;
using GlucoseStatus = Nocturne.Core.Oref.Models.GlucoseStatus;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// The glucose side of a forecast, from oref0 0.7.1: the change per five minutes
/// (<c>lib/glucose-get-last.js</c>) and the eventual glucose (<c>lib/determine-basal/determine-basal.js</c>).
/// </summary>
/// <remarks>
/// Worked out here because the native library does neither: it takes each step between readings as five
/// minutes and never reads their times, and below 80 mg/dL it answers the current glucose as the eventual one.
/// </remarks>
internal static class OrefGlucose
{
    /// <summary>The lowest value oref reads as a measurement (<see cref="IsMeasurement"/>).</summary>
    private const double LowestReading = 39;

    /// <summary>The floor of oref's forecast curves, in mg/dL.</summary>
    internal const double CurveFloor = 39;

    private const double SpacingMinutes = 5;

    /// <summary>oref0 counts what is nearer than this to a reading as the same measurement.</summary>
    private const double SameMinutes = 2.5;

    private const double DeltaMinutes = 7.5;
    private const double ShortMinutes = 17.5;
    private const double LongMinutes = 42.5;

    /// <summary>How far back from the newest reading <see cref="StatusOf"/> looks.</summary>
    internal static readonly TimeSpan StatusWindow = TimeSpan.FromMinutes(45);

    /// <summary>
    /// Whether <paramref name="reading"/> says what the glucose is. A value below <see cref="LowestReading"/> is a
    /// sensor's error code, unless it is above 0 and the source marked it as the stand-in of a LOW (<see cref="SensorRangeSide"/>).
    /// </summary>
    public static bool IsMeasurement(Entry reading) =>
        reading.GlucoseMgdl() is var glucose
        && (glucose >= LowestReading
            || (glucose > 0 && SensorGlucoseWireFields.ParseRangeSide(reading.OutsideSensorRange) is SensorRangeSide.Below));

    /// <summary>
    /// The newest of <paramref name="readings"/> and the older ones nearest to five minutes apart, newest
    /// first, so a sensor that reads each minute gives oref what a five-minute sensor would.
    /// </summary>
    public static List<GlucoseReading> EveryFiveMinutes(IEnumerable<GlucoseReading> readings)
    {
        var sorted = readings.OrderByDescending(r => r.Date).ToList();
        if (sorted.Count == 0)
            return sorted;

        var kept = new List<GlucoseReading> { sorted[0] };
        GlucoseReading? nearest = null;
        for (var i = 1; i < sorted.Count; i++)
        {
            var reading = sorted[i];
            if (nearest is not null && OffSpacing(kept[^1], nearest) <= OffSpacing(kept[^1], reading))
            {
                kept.Add(nearest);
                nearest = null;
            }

            if (MinutesBetween(kept[^1], reading) >= SameMinutes)
                nearest = reading;
        }

        if (nearest is not null)
            kept.Add(nearest);
        return kept;
    }

    /// <summary>
    /// The newest of <paramref name="readings"/> (newest first) and its change per five minutes; null when no
    /// reading of the <see cref="ShortMinutes"/> before it is there to compare it with. oref0 answers a change
    /// of 0 there, which draws a level forecast out of nothing known.
    /// </summary>
    public static GlucoseStatus? StatusOf(IReadOnlyList<GlucoseReading> readings)
    {
        if (readings.Count == 0)
            return null;

        var newest = readings[0];
        var changes = readings
            .Skip(1)
            .Select(r => (Minutes: MinutesBetween(newest, r), Fall: newest.Sgv - r.Sgv))
            .Where(c => c.Minutes >= SameMinutes)
            .Select(c => (c.Minutes, PerFive: c.Fall / c.Minutes * SpacingMinutes))
            .ToList();

        if (Mean(changes, SameMinutes, ShortMinutes) is not { } shortAverage)
            return null;

        return new GlucoseStatus
        {
            Glucose = newest.Sgv,
            Delta = ScaledRounding.Round(Mean(changes, SameMinutes, DeltaMinutes) ?? shortAverage, 2),
            ShortAvgDelta = ScaledRounding.Round(shortAverage, 2),
            LongAvgDelta = ScaledRounding.Round(Mean(changes, ShortMinutes, LongMinutes) ?? shortAverage, 2),
            Date = newest.Date,
        };
    }

    /// <summary>
    /// Where glucose settles once the insulin on board has acted, with half an hour of the change that insulin
    /// does not explain; never below <see cref="CurveFloor"/>.
    /// </summary>
    /// <remarks>
    /// oref0 also raises it to the end of its COB or UAM curve. The library's curves are not oref0's, so
    /// carbs on board are not in it.
    /// </remarks>
    public static double Eventual(GlucoseStatus status, IobData iob, double sensitivity)
    {
        var insulinEffect = ScaledRounding.Round(-iob.Activity * sensitivity * SpacingMinutes, 2);
        double Deviation(double change) => WholeNumber(30 / SpacingMinutes * (change - insulinEffect));

        var deviation = Deviation(Math.Min(status.Delta, status.ShortAvgDelta));
        if (deviation < 0)
            deviation = Deviation(Math.Min(status.ShortAvgDelta, status.LongAvgDelta));
        if (deviation < 0)
            deviation = Deviation(status.LongAvgDelta);

        return Math.Max(CurveFloor, WholeNumber(status.Glucose - iob.Iob * sensitivity) + deviation);
    }

    /// <summary>JavaScript's <c>Math.round</c>.</summary>
    private static double WholeNumber(double value) => Math.Floor(value + 0.5);

    private static double? Mean(IEnumerable<(double Minutes, double PerFive)> changes, double from, double to) =>
        changes.Where(c => c.Minutes >= from && c.Minutes < to).Select(c => (double?)c.PerFive).Average();

    private static double MinutesBetween(GlucoseReading newer, GlucoseReading older) =>
        (newer.Date - older.Date) / 60_000.0;

    private static double OffSpacing(GlucoseReading newer, GlucoseReading older) =>
        Math.Abs(MinutesBetween(newer, older) - SpacingMinutes);
}
