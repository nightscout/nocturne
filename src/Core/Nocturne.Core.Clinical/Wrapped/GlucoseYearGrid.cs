using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// A window's readings on a five-minute grid, plus the readings themselves, read once and shared
/// by every Wrapped glucose fact.
/// </summary>
/// <remarks>
/// <para>
/// The grid runs in real time from the window's first local midnight, one slot every five
/// minutes, so a 23- or 25-hour day has 276 or 300 slots. Every UTC offset in use is a whole
/// number of five minutes, so each slot also falls on one wall-clock slot of its local day
/// (<see cref="LocalSlot"/>). The wall-clock view (<see cref="Wall"/>, 288 slots a day) is what
/// traces are drawn from: a skipped hour is a gap there, and a repeated hour keeps its first pass.
/// </para>
/// <para>
/// A slot takes the reading nearest its instant, within half a slot. A slot with no reading is
/// interpolated only between real readings at most <see cref="MaxInterpolatedSpanSlots"/> slots
/// apart, so fifteen-minute history fills the grid and a longer gap stays a gap.
/// </para>
/// </remarks>
internal sealed class GlucoseYearGrid
{
    internal const int SlotMinutes = 5;
    internal const long SlotMillis = SlotMinutes * 60_000L;
    internal const int SlotsPerDay = 24 * 60 / SlotMinutes;
    internal const int SlotsPerHour = 60 / SlotMinutes;

    /// <summary>Readings closer than this to an instant's first reading are one reading, as in <c>GlucoseCadence</c>.</summary>
    internal const long InstantWindowMillis = 30_000;

    /// <summary>Real readings at most fifteen minutes apart are joined by interpolation.</summary>
    internal const int MaxInterpolatedSpanSlots = 3;

    /// <summary>A day's time in range is reported once at least half of it has readings.</summary>
    internal const double DayDataCoverage = 0.5;

    /// <summary>
    /// Consecutive readings of one value from first to last over at least this long are a stuck or warming-up
    /// sensor rather than steady glucose (<see cref="Stuck"/>).
    /// </summary>
    internal const int StuckRunMinutes = 30;

    internal const double LowMgdl = GlucoseConstants.TargetBottomMgdl;
    internal const double HighMgdl = GlucoseConstants.TargetTopMgdl;
    internal const double VeryHighMgdl = GlucoseConstants.VeryHighMgdl;

    private GlucoseYearGrid(WrappedWindow window, TimeZoneInfo zone)
    {
        Window = window;
        Zone = zone;
        DayCount = window.DayCount;
        DayStartMillis = new long[DayCount + 1];
        for (var d = 0; d <= DayCount; d++)
            DayStartMillis[d] = UnixMillis(StartOfDayUtc(window.From.AddDays(d), zone));
        StartMillis = DayStartMillis[0];
        SlotCount = (int)((DayStartMillis[DayCount] - StartMillis) / SlotMillis);

        DayFirstSlot = new int[DayCount + 1];
        for (var d = 0; d <= DayCount; d++)
            DayFirstSlot[d] = Math.Min(SlotCount, (int)((DayStartMillis[d] - StartMillis + SlotMillis - 1) / SlotMillis));

        Values = new double[SlotCount];
        Array.Fill(Values, double.NaN);
        Real = new bool[SlotCount];
        SlotDay = new int[SlotCount];
        LocalSlot = new int[SlotCount];
        Wall = new int[DayCount * SlotsPerDay];
        Array.Fill(Wall, -1);

        Filled = new int[DayCount];
        InRange = new int[DayCount];
        Below = new int[DayCount];
        Above = new int[DayCount];
        VeryHigh = new int[DayCount];
        Sum = new double[DayCount];
        SumSquares = new double[DayCount];
        HourFilled = new int[24];
        HourInRange = new int[24];

        Mills = [];
        Mgdl = [];
        Side = [];
        Sides = new SensorRangeSide?[SlotCount];
        ReadingDay = [];
        ReadingMinute = [];
    }

    internal WrappedWindow Window { get; }
    internal TimeZoneInfo Zone { get; }
    internal int DayCount { get; }
    internal long StartMillis { get; }

    /// <summary>UTC milliseconds of each local day's start; the last entry is the window's end.</summary>
    internal long[] DayStartMillis { get; }

    internal int SlotCount { get; }

    /// <summary>The first slot of each local day; the last entry is <see cref="SlotCount"/>.</summary>
    internal int[] DayFirstSlot { get; }

    /// <summary>mg/dL per slot, NaN for a gap.</summary>
    internal double[] Values { get; }

    /// <summary>The side of the sensor's range each slot's reading was past; none for an interpolated value.</summary>
    internal SensorRangeSide?[] Sides { get; }

    /// <summary>Whether a slot holds a reading rather than an interpolated value.</summary>
    internal bool[] Real { get; }

    internal int[] SlotDay { get; }

    /// <summary>The wall-clock slot of its local day each slot falls on, 0 to 287.</summary>
    internal int[] LocalSlot { get; }

    /// <summary>Day-major, 288 wall-clock slots a day: the grid slot drawn there, or -1.</summary>
    internal int[] Wall { get; }

    /// <summary>
    /// Whether a slot's reading is one of a run of real readings of one value lasting <see cref="StuckRunMinutes"/>
    /// or more. Such readings still count, but are never a fact's example of steadiness.
    /// </summary>
    internal bool[] Stuck => _stuck ??= StuckRuns();

    private bool[]? _stuck;

    /// <summary>The window's readings, one per instant, in time order.</summary>
    internal long[] Mills { get; private set; }

    internal double[] Mgdl { get; private set; }

    /// <summary>The side of the sensor's range each reading was past.</summary>
    internal SensorRangeSide?[] Side { get; private set; }

    internal int Count { get; private set; }

    /// <summary>Each reading's local day and local minute of that day.</summary>
    internal int[] ReadingDay { get; private set; }

    internal int[] ReadingMinute { get; private set; }

    internal int[] Filled { get; }
    internal int[] InRange { get; }
    internal int[] Below { get; }
    internal int[] Above { get; }
    internal int[] VeryHigh { get; }
    internal double[] Sum { get; }
    internal double[] SumSquares { get; }
    internal int[] HourFilled { get; }
    internal int[] HourInRange { get; }

    internal static GlucoseYearGrid Build(IReadOnlyList<SensorGlucose> readings, WrappedWindow window, TimeZoneInfo zone)
    {
        var grid = new GlucoseYearGrid(window, zone);
        grid.MapLocalSlots();
        grid.LoadReadings(readings);
        grid.FillSlots();
        grid.Tally();
        return grid;
    }

    internal static bool IsInRange(double mgdl) => mgdl >= LowMgdl && mgdl <= HighMgdl;

    private bool[] StuckRuns()
    {
        var stuck = new bool[SlotCount];
        const int minimumSlots = StuckRunMinutes / SlotMinutes + 1;
        var start = 0;
        for (var k = 1; k <= SlotCount; k++)
        {
            if (k < SlotCount && Real[k] && Real[k - 1] && Values[k] == Values[k - 1])
                continue;
            if (Real[start] && k - start >= minimumSlots)
                Array.Fill(stuck, true, start, k - start);
            start = k;
        }
        return stuck;
    }

    internal DateOnly DateOf(int day) => Window.DateOf(day);

    internal int SlotsInDay(int day) => DayFirstSlot[day + 1] - DayFirstSlot[day];

    internal double Coverage(int day)
    {
        var slots = SlotsInDay(day);
        return slots == 0 ? 0 : (double)Filled[day] / slots;
    }

    internal bool HasData(int day) => Filled[day] > 0 && Coverage(day) >= DayDataCoverage;

    internal double DayStandardDeviation(int day) =>
        StandardDeviation(Filled[day], Sum[day], SumSquares[day]);

    internal static double StandardDeviation(long n, double sum, double sumSquares)
    {
        if (n == 0)
            return 0;
        var mean = sum / n;
        return Math.Sqrt(Math.Max(0, sumSquares / n - mean * mean));
    }

    /// <summary>The wall-clock value at a <see cref="Wall"/> index, NaN for a gap.</summary>
    internal double WallValue(int wallIndex)
    {
        var slot = Wall[wallIndex];
        return slot < 0 ? double.NaN : Values[slot];
    }

    internal SensorRangeSide? WallSide(int wallIndex)
    {
        var slot = Wall[wallIndex];
        return slot < 0 ? null : Sides[slot];
    }

    internal bool WallReal(int wallIndex)
    {
        var slot = Wall[wallIndex];
        return slot >= 0 && Real[slot];
    }

    /// <summary><paramref name="length"/> wall-clock slots from <paramref name="wallStart"/>, mg/dL to 0.1, null for gaps.</summary>
    internal double?[] Trace(int wallStart, int length)
    {
        var trace = new double?[length];
        for (var i = 0; i < length; i++)
        {
            var value = WallValue(wallStart + i);
            trace[i] = double.IsNaN(value) ? null : ScaledRounding.Round(value, 1);
        }
        return trace;
    }

    internal double?[] DayTrace(int day) => Trace(day * SlotsPerDay, SlotsPerDay);

    /// <summary>The local wall-clock time a slot starts at.</summary>
    internal DateTime LocalStartOf(int slot) =>
        DateOf(SlotDay[slot]).ToDateTime(TimeOnly.MinValue).AddMinutes(LocalSlot[slot] * SlotMinutes);

    internal DateTime LocalTimeOfReading(int reading) =>
        DateTime.SpecifyKind(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UnixEpoch.AddMilliseconds(Mills[reading]), Zone),
            DateTimeKind.Unspecified);

    /// <summary>The first reading at or after <paramref name="millis"/>, or <see cref="Count"/>.</summary>
    internal int FirstReadingAtOrAfter(long millis)
    {
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (Mills[mid] < millis)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    /// <summary>The reading nearest <paramref name="millis"/> within <paramref name="toleranceMillis"/>, or -1.</summary>
    internal int NearestReading(long millis, long toleranceMillis)
    {
        var after = FirstReadingAtOrAfter(millis);
        var best = -1;
        var bestDistance = long.MaxValue;
        for (var i = Math.Max(0, after - 1); i <= Math.Min(Count - 1, after); i++)
        {
            var distance = Math.Abs(Mills[i] - millis);
            if (distance <= toleranceMillis && distance < bestDistance)
            {
                best = i;
                bestDistance = distance;
            }
        }
        return best;
    }

    internal static long UnixMillis(DateTime utc) => (utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;

    /// <summary>
    /// The instant a local date begins. Where a zone skips midnight the day begins at the first
    /// wall-clock time that exists; where midnight repeats, at its first pass.
    /// </summary>
    internal static DateTime StartOfDayUtc(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(SlotMinutes);
        return ToUtc(local, zone);
    }

    /// <summary>The instant a local wall-clock time occurs on a date, or null where the zone skips it.</summary>
    internal static long? LocalMillis(DateOnly date, int minuteOfDay, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified).AddMinutes(minuteOfDay);
        return zone.IsInvalidTime(local) ? null : UnixMillis(ToUtc(local, zone));
    }

    /// <summary>A valid local time as UTC, taking a repeated time at its first pass.</summary>
    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        if (!zone.IsAmbiguousTime(local))
            return TimeZoneInfo.ConvertTimeToUtc(local, zone);

        var offsets = zone.GetAmbiguousTimeOffsets(local);
        var firstPass = offsets[0];
        foreach (var offset in offsets)
        {
            if (offset > firstPass)
                firstPass = offset;
        }
        return DateTime.SpecifyKind(local - firstPass, DateTimeKind.Utc);
    }

    private void MapLocalSlots()
    {
        for (var d = 0; d < DayCount; d++)
        {
            int first = DayFirstSlot[d], end = DayFirstSlot[d + 1];
            if (end <= first)
                continue;

            var firstUtc = DateTime.UnixEpoch.AddMilliseconds(StartMillis + first * SlotMillis);
            var lastUtc = DateTime.UnixEpoch.AddMilliseconds(StartMillis + (end - 1) * SlotMillis);
            var firstOffset = Zone.GetUtcOffset(firstUtc);
            var steady = firstOffset == Zone.GetUtcOffset(lastUtc);
            var firstMinute = (int)(firstUtc + firstOffset).TimeOfDay.TotalMinutes;

            for (var k = first; k < end; k++)
            {
                int minute;
                if (steady)
                {
                    minute = firstMinute + (k - first) * SlotMinutes;
                }
                else
                {
                    var utc = DateTime.UnixEpoch.AddMilliseconds(StartMillis + k * SlotMillis);
                    minute = (int)(utc + Zone.GetUtcOffset(utc)).TimeOfDay.TotalMinutes;
                }

                var local = Math.Clamp(minute / SlotMinutes, 0, SlotsPerDay - 1);
                SlotDay[k] = d;
                LocalSlot[k] = local;
            }
        }
    }

    private void LoadReadings(IReadOnlyList<SensorGlucose> readings)
    {
        var endMillis = DayStartMillis[DayCount];
        var mills = new long[readings.Count];
        var values = new (double Mgdl, SensorRangeSide? Side)[readings.Count];
        var n = 0;
        var sorted = true;
        var previous = long.MinValue;

        for (var i = 0; i < readings.Count; i++)
        {
            var reading = readings[i];
            var value = reading.Mgdl;
            if (!GlucoseStatistics.IsPlausibleReading(value))
                continue;
            var at = reading.Mills;
            if (at < StartMillis || at >= endMillis)
                continue;
            if (at < previous)
                sorted = false;
            previous = at;
            mills[n] = at;
            values[n] = (value, reading.OutsideSensorRange);
            n++;
        }

        if (!sorted)
            Array.Sort(mills, values, 0, n);

        // Readings of one instant are one reading, the lowest of them whatever order they came in, a stand-in first.
        var mgdl = new double[n];
        var side = new SensorRangeSide?[n];
        var count = 0;
        for (var first = 0; first < n;)
        {
            var lowest = values[first];
            var last = first;
            while (last + 1 < n && mills[last + 1] - mills[first] <= InstantWindowMillis)
            {
                last++;
                if (values[last].Mgdl < lowest.Mgdl
                    || (values[last].Mgdl == lowest.Mgdl && values[last].Side.WinsTieOver(lowest.Side)))
                    lowest = values[last];
            }
            mills[count] = mills[first];
            (mgdl[count], side[count]) = lowest;
            count++;
            first = last + 1;
        }

        Mills = mills;
        Mgdl = mgdl;
        Side = side;
        Count = count;
        ReadingDay = new int[count];
        ReadingMinute = new int[count];

        for (var i = 0; i < count; i++)
        {
            var offset = Mills[i] - StartMillis;
            var slot = Math.Min(SlotCount - 1, (int)(offset / SlotMillis));
            ReadingDay[i] = SlotDay[slot];
            ReadingMinute[i] = Math.Min(
                24 * 60 - 1,
                LocalSlot[slot] * SlotMinutes + (int)(offset % SlotMillis / 60_000));
        }
    }

    private void FillSlots()
    {
        if (SlotCount == 0)
            return;

        var distance = new long[SlotCount];
        for (var i = 0; i < Count; i++)
        {
            var offset = Mills[i] - StartMillis;
            var slot = Math.Min(SlotCount - 1, (int)((offset + SlotMillis / 2) / SlotMillis));
            var away = Math.Abs(offset - slot * SlotMillis);
            if (!Real[slot] || away < distance[slot])
            {
                Real[slot] = true;
                Values[slot] = Mgdl[i];
                Sides[slot] = Side[i];
                distance[slot] = away;
            }
        }

        var lastReal = -1;
        for (var k = 0; k < SlotCount; k++)
        {
            if (!Real[k])
                continue;
            var span = k - lastReal;
            if (lastReal >= 0 && span > 1 && span <= MaxInterpolatedSpanSlots)
            {
                for (var j = lastReal + 1; j < k; j++)
                {
                    var t = (double)(j - lastReal) / span;
                    Values[j] = Values[lastReal] + (Values[k] - Values[lastReal]) * t;
                }
            }
            lastReal = k;
        }

        for (var k = 0; k < SlotCount; k++)
        {
            var wall = SlotDay[k] * SlotsPerDay + LocalSlot[k];
            var held = Wall[wall];
            if (held < 0 || (double.IsNaN(Values[held]) && !double.IsNaN(Values[k])))
                Wall[wall] = k;
        }
    }

    private void Tally()
    {
        for (var k = 0; k < SlotCount; k++)
        {
            var value = Values[k];
            if (double.IsNaN(value))
                continue;

            var day = SlotDay[k];
            var hour = LocalSlot[k] / SlotsPerHour;
            Filled[day]++;
            Sum[day] += value;
            SumSquares[day] += value * value;
            HourFilled[hour]++;

            if (value < LowMgdl)
            {
                Below[day]++;
            }
            else if (value <= HighMgdl)
            {
                InRange[day]++;
                HourInRange[hour]++;
            }
            else
            {
                Above[day]++;
                if (value > VeryHighMgdl)
                    VeryHigh[day]++;
            }
        }
    }
}
