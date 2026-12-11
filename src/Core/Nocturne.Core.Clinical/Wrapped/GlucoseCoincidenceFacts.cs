using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// The Wrapped facts about readings that matched something by chance: the date, the clock, the
/// other end of the day, or themselves.
/// </summary>
internal static class GlucoseCoincidenceFacts
{
    internal const int MinCount = 5;

    /// <summary>The most matches or runs a fact lists; its count still counts every one.</summary>
    internal const int MaxListed = 400;

    /// <summary>Months that read as one digit after the point, January to September.</summary>
    internal const int DateMatchLastMonth = 9;

    /// <summary>How far from 00:00 or 12:00 a reading may be to stand for it.</summary>
    internal const long NoonMidnightToleranceMillis = 5 * 60_000;

    internal const int SameValueRunLength = 5;

    private const int Noon = 12 * 60;

    /// <summary>
    /// mmol/L only: days on which a reading showed the date as day.month, 7.5 on 7 May.
    /// </summary>
    internal static DateMatchFact? DateMatch(GlucoseYearGrid grid, GlucoseUnit unit, int seed)
    {
        if (unit != GlucoseUnit.Mmol)
            return null;

        var days = new List<int>();
        var values = new List<int>();
        for (var i = 0; i < grid.Count; i++)
        {
            var day = grid.ReadingDay[i];
            if (days.Count > 0 && days[^1] == day)
                continue;
            var date = grid.DateOf(day);
            if (date.Month > DateMatchLastMonth)
                continue;
            var key = date.Day * 10 + date.Month;
            if (DisplayedGlucose.Key(grid.Mgdl[i], unit) != key)
                continue;
            days.Add(day);
            values.Add(key);
        }

        if (days.Count < MinCount)
            return null;

        var pick = SeededPick.Below(days.Count, seed, 0x0DA7E);
        return new DateMatchFact(days.Count, days, new DayValue(days[pick], DisplayedGlucose.Value(values[pick], unit)));
    }

    /// <summary>
    /// Readings that showed the time they were taken at. mmol/L: the 24-hour hour and the tens of
    /// minutes, 12.3 from 12:30 to 12:39. mg/dL: the digits of the 12-hour time, 123 at 1:23.
    /// </summary>
    internal static ClockMatchFact? ClockMatch(GlucoseYearGrid grid, GlucoseUnit unit, int seed)
    {
        var matches = new List<ClockMatchReading>();
        for (var i = 0; i < grid.Count; i++)
        {
            var minute = grid.ReadingMinute[i];
            var key = DisplayedGlucose.Key(grid.Mgdl[i], unit);
            if (key != ClockKey(minute, unit))
                continue;
            matches.Add(new ClockMatchReading(grid.ReadingDay[i], minute, DisplayedGlucose.Value(key, unit)));
        }

        if (matches.Count < MinCount)
            return null;

        var example = matches[SeededPick.Below(matches.Count, seed, 0xC10C)];
        return new ClockMatchFact(matches.Count, SeededPick.Spread(matches, MaxListed), example);
    }

    /// <summary>The displayed key a clock time reads as in <paramref name="unit"/>.</summary>
    internal static int ClockKey(int minuteOfDay, GlucoseUnit unit)
    {
        var hour = minuteOfDay / 60;
        var minute = minuteOfDay % 60;
        if (unit == GlucoseUnit.Mmol)
            return hour * 10 + minute / 10;

        var hour12 = hour % 12 == 0 ? 12 : hour % 12;
        return hour12 * 100 + minute;
    }

    /// <summary>Days whose readings nearest 00:00 and 12:00, each within five minutes, showed the same value.</summary>
    internal static NoonMidnightFact? NoonMidnight(GlucoseYearGrid grid, GlucoseUnit unit)
    {
        var pairs = new List<NoonMidnightPair>();
        var matched = new List<int>();
        for (var d = 0; d < grid.DayCount; d++)
        {
            var midnight = grid.NearestReading(grid.DayStartMillis[d], NoonMidnightToleranceMillis);
            if (midnight < 0)
                continue;
            if (GlucoseYearGrid.LocalMillis(grid.DateOf(d), Noon, grid.Zone) is not { } noonAt)
                continue;
            var noon = grid.NearestReading(noonAt, NoonMidnightToleranceMillis);
            if (noon < 0)
                continue;

            pairs.Add(new NoonMidnightPair(
                d,
                ScaledRounding.Round(grid.Mgdl[midnight], 1),
                ScaledRounding.Round(grid.Mgdl[noon], 1)));
            if (DisplayedGlucose.Key(grid.Mgdl[midnight], unit) == DisplayedGlucose.Key(grid.Mgdl[noon], unit))
                matched.Add(d);
        }

        return matched.Count < MinCount ? null : new NoonMidnightFact(matched.Count, pairs, matched);
    }

    /// <summary>
    /// Runs of five or more consecutive five-minute readings that showed one value. A stuck sensor's readings
    /// (<see cref="GlucoseYearGrid.Stuck"/>) break a run rather than make one.
    /// </summary>
    internal static FiveInARowFact? FiveInARow(GlucoseYearGrid grid, GlucoseUnit unit)
    {
        var runs = new List<SameValueRun>();
        SameValueRun? longest = null;
        int runStart = -1, runKey = -1;
        for (var k = 0; k <= grid.SlotCount; k++)
        {
            var key = k < grid.SlotCount && grid.Real[k] && !grid.Stuck[k] ? DisplayedGlucose.Key(grid.Values[k], unit) : -1;
            if (key >= 0 && key == runKey)
                continue;

            var length = k - runStart;
            if (runKey >= 0 && length >= SameValueRunLength)
            {
                var run = new SameValueRun(
                    grid.SlotDay[runStart],
                    grid.LocalSlot[runStart] * GlucoseYearGrid.SlotMinutes,
                    DisplayedGlucose.Value(runKey, unit),
                    length);
                runs.Add(run);
                if (longest is null || length > longest.Length)
                    longest = run;
            }

            runStart = k;
            runKey = key;
        }

        return runs.Count < MinCount || longest is null
            ? null
            : new FiveInARowFact(runs.Count, SeededPick.Spread(runs, MaxListed), longest);
    }
}
