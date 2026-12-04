using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

/// <summary>Synthetic sensor readings on fixed dates, for the Wrapped glucose calculators.</summary>
internal static class SyntheticGlucose
{
    internal static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    internal static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    internal static DateOnly Date(int month, int day) => new(2026, month, day);

    internal static WrappedWindow Window(DateOnly from, DateOnly to) => new(from, to);

    internal static WrappedWindow Year => new(Date(1, 1), Date(12, 31));

    /// <summary>The mg/dL a reading needs to show <paramref name="mmol"/> to one decimal.</summary>
    internal static double Mmol(double mmol) => mmol * GlucoseConstants.MgdlPerMmol;

    /// <summary>
    /// A reading every <paramref name="cadenceMinutes"/> over the local days, valued by
    /// <paramref name="mgdlAt"/> from the local time; NaN leaves a gap.
    /// </summary>
    internal static List<SensorGlucose> Series(
        DateOnly from,
        DateOnly toInclusive,
        Func<DateTime, double> mgdlAt,
        TimeZoneInfo? zone = null,
        int cadenceMinutes = 5)
    {
        zone ??= Utc;
        var start = GlucoseYearGrid.StartOfDayUtc(from, zone);
        var end = GlucoseYearGrid.StartOfDayUtc(toInclusive.AddDays(1), zone);
        var readings = new List<SensorGlucose>();
        for (var at = start; at < end; at = at.AddMinutes(cadenceMinutes))
        {
            var local = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(at, zone), DateTimeKind.Unspecified);
            var mgdl = mgdlAt(local);
            if (!double.IsNaN(mgdl))
                readings.Add(Reading(at, mgdl));
        }
        return readings;
    }

    /// <summary>One reading per value, five minutes apart from <paramref name="startLocal"/>.</summary>
    internal static List<SensorGlucose> Sequence(DateTime startLocal, IEnumerable<double> mgdl, TimeZoneInfo? zone = null)
    {
        var readings = new List<SensorGlucose>();
        var at = startLocal;
        foreach (var value in mgdl)
        {
            readings.Add(At(at, value, zone));
            at = at.AddMinutes(5);
        }
        return readings;
    }

    internal static SensorGlucose At(DateTime local, double mgdl, TimeZoneInfo? zone = null) =>
        Reading(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone ?? Utc), mgdl);

    internal static SensorGlucose Reading(DateTime utc, double mgdl) =>
        new() { Timestamp = DateTime.SpecifyKind(utc, DateTimeKind.Utc), Mgdl = mgdl };

    internal static WrappedGlucoseFacts Compute(
        IReadOnlyList<SensorGlucose> readings,
        WrappedWindow window,
        GlucoseUnit unit = GlucoseUnit.MgDl,
        TimeZoneInfo? zone = null,
        int seed = 7,
        WrappedSleepWindow? sleep = null) =>
        WrappedGlucoseYear.Compute(readings, window, zone ?? Utc, unit, seed, sleep);

    internal static GlucoseYearGrid Grid(IReadOnlyList<SensorGlucose> readings, WrappedWindow window, TimeZoneInfo? zone = null) =>
        GlucoseYearGrid.Build(readings, window, zone ?? Utc);
}
