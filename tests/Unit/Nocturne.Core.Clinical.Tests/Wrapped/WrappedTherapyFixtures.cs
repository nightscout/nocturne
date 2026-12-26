using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

/// <summary>Records for the therapy calculator tests, placed from a fixed local midnight in UTC.</summary>
internal static class WrappedTherapyFixtures
{
    public const long Minute = 60_000;
    public const long Hour = 60 * Minute;
    public const long Day = 24 * Hour;

    /// <summary>Monday 2 March 2026, 00:00 UTC.</summary>
    public static readonly long T0 = new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    public static long At(int day, int hour, int minute = 0) => T0 + day * Day + hour * Hour + minute * Minute;

    /// <summary>A reading every 5 minutes over <c>[from, to)</c>, valued by the minutes since <paramref name="from"/>.</summary>
    public static IEnumerable<GlucoseSample> Readings(long from, long to, Func<long, double> mgdl)
    {
        for (var at = from; at < to; at += 5 * Minute)
            yield return new GlucoseSample(at, mgdl((at - from) / Minute));
    }

    public static IEnumerable<GlucoseSample> Flat(long from, long to, double mgdl) => Readings(from, to, _ => mgdl);

    /// <summary>A rise of <paramref name="peakRise"/> over 60 minutes and back down by 120, from <paramref name="start"/>.</summary>
    public static IEnumerable<GlucoseSample> MealCurve(long meal, double start, double peakRise) =>
        Readings(meal, meal + 3 * Hour + Minute, m => m <= 60 ? start + peakRise * m / 60 : Math.Max(start, start + peakRise * (120 - m) / 60));

    public static InsulinDose Manual(long at, double units, Guid? correlation = null) => new(at, units, false, correlation);

    public static InsulinDose Automatic(long at, double units) => new(at, units, true);

    public static Bolus ManualBolus(long at, double units) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime,
        Insulin = units,
        Kind = BolusKind.Manual,
    };

    public static Bolus AutomaticBolus(long at, double units)
    {
        var bolus = ManualBolus(at, units);
        bolus.Kind = BolusKind.Algorithm;
        return bolus;
    }

    /// <summary><paramref name="units"/> at a constant rate over <paramref name="hours"/>.</summary>
    public static Bolus SquareBolus(long at, double units, int hours)
    {
        var bolus = ManualBolus(at, units);
        bolus.BolusType = BolusType.Square;
        bolus.Duration = hours * 60;
        return bolus;
    }

    public static CarbEvent Carbs(long at, double grams, Guid? correlation = null) => new(at, grams, correlation);

    public static TempBasal Temp(long start, long end, double rate, double? scheduled = 1.0, TempBasalOrigin origin = TempBasalOrigin.Algorithm, string device = "pump") => new()
    {
        Id = Guid.NewGuid(),
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(end).UtcDateTime,
        Rate = rate,
        ScheduledRate = scheduled,
        Origin = origin,
        Device = device,
    };

    public static DeviceEvent Event(long at, DeviceEventType type) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime,
        EventType = type,
    };

    public static WrappedStepSample Steps(long at, double steps) => new(at, steps);
}
