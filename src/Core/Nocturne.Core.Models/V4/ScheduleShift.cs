namespace Nocturne.Core.Models.V4;

/// <summary>
/// How a profile activation's timeshift and percentage apply to its schedules: the one rule every
/// schedule reader goes through.
/// </summary>
/// <remarks>
/// A shift of +H hours starts each entry H hours later, so the 06:00 entry of a +2 h activation takes
/// effect at 08:00: AndroidAPS reads its blocks at <c>secondsFromMidnight - timeShiftHours * 3600</c>
/// (<c>BlockExtension.getShiftedTimeSecs</c>) and Nightscout 15.0.9 reads an AAPS switch the same way
/// (<c>lib/profilefunctions.js</c> <c>getValueByTime</c>). Both cut the shift to whole hours, truncated
/// towards zero, and Nightscout looks a time up at its nearest minute. Basal scales by the percentage;
/// sensitivity and carb ratio by its inverse.
/// </remarks>
public static class ScheduleShift
{
    private const long MillisPerHour = 3_600_000;
    private const long MillisPerMinute = 60_000;
    private const int SecondsPerHour = 3_600;
    private const int SecondsPerDay = 86_400;

    /// <summary>The shift in whole hours, within a day.</summary>
    public static int WholeHours(long timeshiftMs) => (int)(timeshiftMs / MillisPerHour % 24);

    /// <summary><paramref name="mills"/> at its nearest minute, a half minute rounding up.</summary>
    public static long NearestMinute(long mills)
    {
        var halfUp = mills + MillisPerMinute / 2;
        return halfUp - (halfUp % MillisPerMinute + MillisPerMinute) % MillisPerMinute;
    }

    /// <summary>The schedule second an activation shifted by <paramref name="timeshiftMs"/> reads at <paramref name="mills"/>.</summary>
    /// <param name="mills">The instant read, at its nearest minute.</param>
    /// <param name="zone">The schedule's timezone; null reads as UTC.</param>
    /// <param name="timeshiftMs">The activation's timeshift; whole hours count.</param>
    public static int SecondOfDayAt(long mills, TimeZoneInfo? zone, long timeshiftMs) =>
        Wrapped(ScheduleEntryTime.SecondsOfDay(NearestMinute(mills), zone) - WholeHours(timeshiftMs) * SecondsPerHour);

    /// <summary>The local second of the day an entry starting at <paramref name="entrySeconds"/> takes effect at.</summary>
    public static int TakesEffectAtSecond(int entrySeconds, long timeshiftMs) =>
        Wrapped(entrySeconds + WholeHours(timeshiftMs) * SecondsPerHour);

    /// <summary>
    /// The first instant <see cref="SecondOfDayAt"/> reads an entry starting at <paramref name="entrySeconds"/>
    /// of <paramref name="localDay"/>: the local time it takes effect, less the half minute the lookup rounds by.
    /// </summary>
    public static long TakesEffectAt(DateOnly localDay, int entrySeconds, TimeZoneInfo zone, long timeshiftMs)
    {
        var local = localDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified)
            .AddSeconds(entrySeconds + WholeHours(timeshiftMs) * SecondsPerHour);
        return TimeZoneHelper.LocalToUtc(local, zone).ToMills() - MillisPerMinute / 2;
    }

    /// <summary>A basal rate under <paramref name="percentage"/>.</summary>
    public static double Basal(double value, double percentage) => value * percentage / 100.0;

    /// <summary>A sensitivity or carb ratio under <paramref name="percentage"/>; unscaled when it is not positive.</summary>
    public static double Inverse(double value, double percentage) =>
        percentage > 0 ? value * 100.0 / percentage : value;

    private static int Wrapped(int seconds) => (seconds % SecondsPerDay + SecondsPerDay) % SecondsPerDay;
}
