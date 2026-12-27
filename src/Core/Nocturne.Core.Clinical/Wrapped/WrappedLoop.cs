using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <param name="Changes">Temp basals the algorithm set and boluses it gave.</param>
/// <param name="Unannounced">Rises no carb entry announced that the loop answered (<see cref="UnannouncedRises.Find"/>, corroborated).</param>
public sealed record WrappedLoopResult(int Changes, int Unannounced);

/// <param name="NightLoopPercent">The loop's share of the insulin delivered from 00:00 to 06:00.</param>
/// <param name="DayYouPercent">The person's share of the insulin delivered from 08:00 to 21:00.</param>
/// <param name="HourlyLoopShare">The loop's share of each local hour's insulin, null for an hour with none.</param>
public sealed record WrappedSharedWorkResult(double NightLoopPercent, double DayYouPercent, IReadOnlyList<double?> HourlyLoopShare);

/// <param name="Minute">Minutes after the night's start, 22:00.</param>
/// <param name="Up">More insulin: an automatic bolus, or a temp above the rate it replaced.</param>
public readonly record struct WrappedLoopChange(int Minute, bool Up);

/// <param name="Date">The local date the night starts on.</param>
/// <param name="Trace">Glucose every 5 minutes from 22:00, mg/dL, null for gaps.</param>
/// <param name="WakeMgdl">The reading nearest 07:00.</param>
public sealed record WrappedBusyNightResult(DateOnly Date, IReadOnlyList<double?> Trace, IReadOnlyList<WrappedLoopChange> Changes, double WakeMgdl);

/// <summary>
/// The delivered and scheduled basal a year in review reads, from the temp basal records alone. Loop Analysis reads the
/// same split from the pump's records against the basal schedule; a year is read here without the schedule.
/// </summary>
public static class WrappedInsulin
{
    /// <summary>
    /// Temp basals clipped as the statistics clip them (<see cref="StatisticsService.ClipOverlappingTempBasals"/>), each
    /// delivering its rate under its origin and replacing its <see cref="TempBasal.ScheduledRate"/>. A gap between two
    /// temps of at most <see cref="NetInsulinAboveSchedule.MaxInferredGapMs"/> is taken to run the rate the temp before it
    /// replaced, as an inferred stretch, which belongs to the person: Loop Analysis infers the same gaps from the schedule.
    /// </summary>
    /// <param name="boluses">An extended one gives its insulin over its duration (<see cref="NetInsulinAboveSchedule.Given"/>).</param>
    /// <param name="until">Where a temp with no end and an extended bolus stop: the end of the window.</param>
    /// <param name="suspensions">As for <see cref="StatisticsService.ClipOverlappingTempBasals"/>; none when null.</param>
    public static NetInsulinAboveSchedule Build(
        IEnumerable<TempBasal> tempBasals, IReadOnlyCollection<Bolus> boluses, long until, PumpSuspensions? suspensions = null)
    {
        var clipped = StatisticsService.ClipOverlappingTempBasals(tempBasals, suspensions ?? PumpSuspensions.None, until)
            .Where(t => t.EndMills > t.StartMills)
            .OrderBy(t => t.StartMills)
            .ToList();
        var delivered = new List<DeliveredBasalSegment>();
        var scheduled = new List<RateSegment>();
        TempBasal? previous = null;
        foreach (var temp in clipped)
        {
            var end = temp.EndMills!.Value;
            if (previous is { EndMills: { } gapStart } && temp.StartMills > gapStart
                && temp.StartMills - gapStart <= NetInsulinAboveSchedule.MaxInferredGapMs
                && (previous.ScheduledRate ?? temp.ScheduledRate) is { } fill)
            {
                delivered.Add(new DeliveredBasalSegment(gapStart, temp.StartMills, fill, BasalDeliveryOrigin.Inferred));
                scheduled.Add(new RateSegment(gapStart, temp.StartMills, fill));
            }

            var rate = temp.DeliveredRate();
            if (rate is { } known)
                delivered.Add(new DeliveredBasalSegment(temp.StartMills, end, known, temp.Origin.ToDeliveryOrigin(), temp.KnownBolusRate, temp.Beside?.Temp.Origin.ToDeliveryOrigin()));
            if (temp.ScheduledRate is { } replaced)
                scheduled.Add(new RateSegment(temp.StartMills, end, replaced));
            if (previous?.EndMills is not { } last || end > last)
                previous = temp;
        }
        return new NetInsulinAboveSchedule(
            delivered, scheduled, boluses.Select(InsulinDose.Of), boluses.SelectMany(b => InsulinDose.GivenBy(b, until)));
    }
}

/// <summary>
/// What the AID system did over the year, from what it uploaded: the temp basals its algorithm set
/// (<see cref="TempBasalOrigin.Algorithm"/>) and the boluses it gave (<see cref="InsulinDose.Automatic"/>), the split
/// <see cref="NetInsulinOrigin"/> draws for every Loop Analysis page.
/// </summary>
public static class WrappedLoop
{
    /// <summary>The night of a busy night starts at this local hour.</summary>
    public const int NightStartHour = 22;

    /// <summary>The night of a busy night ends at this local hour the next day.</summary>
    public const int NightEndHour = 7;

    /// <summary>Points of a night's trace: 22:00 to 07:00 every 5 minutes.</summary>
    public const int NightTracePoints = 108;

    public const double MinimumNightCoverage = 0.9;

    /// <summary>How far from 07:00 the wake reading may be.</summary>
    public const long WakeToleranceMs = 10 * LocalSlotBinning.MinuteMs;

    public const double InRangeLowMgdl = 70;

    public const double InRangeHighMgdl = 180;

    /// <summary>The hours, from and to, of the night the loop's share is read over.</summary>
    public const int SharedNightFromHour = 0, SharedNightToHour = 6;

    /// <summary>The hours, from and to, of the day the person's share is read over.</summary>
    public const int SharedDayFromHour = 8, SharedDayToHour = 21;

    /// <summary>
    /// Every distinct algorithm temp basal and automatic bolus in <c>[from, to)</c>, and the unannounced rises the loop
    /// answered there. Null when the AID system made no change.
    /// </summary>
    /// <param name="insulin">From <see cref="WrappedInsulin.Build"/>; corroborates a rise.</param>
    public static WrappedLoopResult? Loop(
        IReadOnlyCollection<TempBasal> tempBasals, NetInsulinAboveSchedule insulin, IEnumerable<GlucoseSample> glucose,
        IReadOnlyList<CarbEvent> carbs, long from, long to)
    {
        var changes = AlgorithmTempStarts(tempBasals, from, to).Count
            + insulin.Doses.Count(d => d.Automatic && d.Mills >= from && d.Mills < to);
        if (changes == 0)
            return null;

        var rises = UnannouncedRises.Find(WrappedTherapyMath.Readings(glucose), IntervalSet.Empty, carbs, insulin, requireCorroboration: true);
        return new WrappedLoopResult(changes, rises.Anchors.Count(a => a.Mills >= from && a.Mills < to));
    }

    /// <summary>
    /// The insulin delivered each local hour, an extended bolus in the hours it was given in, the loop's being the
    /// algorithm's temps and automatic boluses and the person's everything else: their boluses, their temps and the
    /// schedule. Null when the loop delivered nothing, or the night or the day hours had no insulin.
    /// </summary>
    /// <param name="insulin">From <see cref="WrappedInsulin.Build"/>.</param>
    public static WrappedSharedWorkResult? SharedWork(NetInsulinAboveSchedule insulin, TimeZoneInfo zone, long from, long to)
    {
        var loop = new double[24];
        var total = new double[24];
        foreach (var piece in insulin.Pieces)
        {
            if (piece.Delivered is not { } rate || rate <= 0)
                continue;
            var start = Math.Max(from, piece.Start);
            var end = Math.Min(to, piece.End);
            if (end <= start)
                continue;
            var byLoop = piece.BasalOrigin == NetInsulinOrigin.AlgorithmTemp ? piece.Basal!.Value : 0;
            LocalSlotBinning.Distribute(start, end, zone, 60, (local, ms) =>
            {
                var units = rate * ms / LocalSlotBinning.HourMs;
                total[local.Hour] += units;
                loop[local.Hour] += byLoop * ms / LocalSlotBinning.HourMs;
            });
        }
        foreach (var dose in insulin.Given.Where(d => d.Mills >= from && d.Mills < to))
        {
            var hour = LocalSlotBinning.LocalTime(dose.Mills, zone).Hour;
            total[hour] += dose.Units;
            if (dose.Automatic)
                loop[hour] += dose.Units;
        }

        double Over(double[] units, int fromHour, int toHour) => units[fromHour..toHour].Sum();
        var nightTotal = Over(total, SharedNightFromHour, SharedNightToHour);
        var dayTotal = Over(total, SharedDayFromHour, SharedDayToHour);
        if (loop.Sum() <= 0 || nightTotal <= 0 || dayTotal <= 0)
            return null;

        double Share(double part, double whole) => ScaledRounding.Round(part * 100 / whole, 0);
        return new WrappedSharedWorkResult(
            Share(Over(loop, SharedNightFromHour, SharedNightToHour), nightTotal),
            Share(dayTotal - Over(loop, SharedDayFromHour, SharedDayToHour), dayTotal),
            [.. Enumerable.Range(0, 24).Select(h => total[h] > 0 ? Share(loop[h], total[h]) : (double?)null)]);
    }

    /// <summary>
    /// The night, 22:00 to 07:00 local and wholly in <c>[from, to)</c>, with the most loop changes whose trace has
    /// <see cref="MinimumNightCoverage"/> and whose wake reading is in range; the earlier on a tie. Null when no night
    /// with a change qualifies.
    /// </summary>
    public static WrappedBusyNightResult? BusyNight(
        IReadOnlyCollection<TempBasal> tempBasals, IEnumerable<InsulinDose> doses, IEnumerable<GlucoseSample> glucose,
        TimeZoneInfo zone, long from, long to)
    {
        var readings = WrappedTherapyMath.Readings(glucose);
        var changes = AlgorithmTempStarts(tempBasals, from, to)
            .Select(t => (t.Mills, t.Up))
            .Concat(doses.Where(d => d.Automatic && d.Units > 0 && d.Mills >= from && d.Mills < to).Select(d => (d.Mills, Up: true)))
            .OrderBy(c => c.Mills)
            .ToList();
        if (changes.Count == 0)
            return null;

        WrappedBusyNightResult? best = null;
        var lastDay = LocalSlotBinning.LocalDay(to, zone);
        for (var day = LocalSlotBinning.LocalDay(from, zone).AddDays(-1); day <= lastDay; day = day.AddDays(1))
        {
            var start = LocalSlotBinning.LocalInstantMills(day, NightStartHour, zone);
            var end = LocalSlotBinning.LocalInstantMills(day.AddDays(1), NightEndHour, zone);
            if (start < from || end > to)
                continue;
            var first = SortedSearch.FirstEndingAfter(changes, start - 1, static c => c.Mills);
            var count = 0;
            while (first + count < changes.Count && changes[first + count].Mills < end)
                count++;
            if (count == 0 || (best is not null && count <= best.Changes.Count))
                continue;

            var trace = WrappedTherapyMath.Trace(readings, start, NightTracePoints);
            if (WrappedTherapyMath.Coverage(trace) < MinimumNightCoverage
                || WrappedTherapyMath.Nearest(readings, end, WakeToleranceMs) is not { } wake
                || wake < InRangeLowMgdl || wake > InRangeHighMgdl)
                continue;

            best = new WrappedBusyNightResult(
                day,
                trace,
                [.. changes.Skip(first).Take(count).Select(c => new WrappedLoopChange((int)((c.Mills - start) / LocalSlotBinning.MinuteMs), c.Up))],
                wake);
        }
        return best;
    }

    /// <summary>
    /// Whether <c>[from, to)</c> holds automatic boluses but no algorithm temp basal. Every loop that gives automatic
    /// boluses also sets temps, so their absence means the temp basal records were not copied (a relay connector may
    /// leave them out), not that the schedule ran; what the schedule fill stands in for is then not known.
    /// </summary>
    public static bool AlgorithmTempsMissing(IEnumerable<TempBasal> tempBasals, IEnumerable<InsulinDose> doses, long from, long to) =>
        doses.Any(d => d.Automatic && d.Mills >= from && d.Mills < to)
        && !tempBasals.Any(t => IsAlgorithmTemp(t) && t.StartMills >= from && t.StartMills < to);

    /// <summary>
    /// The algorithm's temp basals starting in <c>[from, to)</c>, each once however many devices reported it
    /// (<see cref="DistinctTempBasals"/>), at the start of its first copy, with whether a copy gave more than the rate it
    /// replaced: above <see cref="TempBasal.ScheduledRate"/> where both are known, else a positive
    /// <see cref="TempBasal.Percent"/>. Records that start together, as a cancel and the temp after it, are one change,
    /// also where their copies do not start together.
    /// </summary>
    internal static List<(long Mills, bool Up)> AlgorithmTempStarts(IReadOnlyCollection<TempBasal> tempBasals, long from, long to)
    {
        var startOf = new Dictionary<(string Stream, long Start), long>();
        var changes = new Dictionary<long, bool>();
        foreach (var copies in new DistinctTempBasals(tempBasals).Of(tempBasals.Where(IsAlgorithmTemp))
            .OrderBy(copies => copies.Min(t => t.StartMills)))
        {
            var records = copies.Select(t => (StatisticsService.TempBasalStreamKey(t), t.StartMills)).ToList();
            var start = records.Min(record => startOf.GetValueOrDefault(record, record.StartMills));
            foreach (var record in records)
                startOf.TryAdd(record, start);
            changes[start] = changes.GetValueOrDefault(start) || copies.Any(GaveMore);
        }
        return [.. changes.Where(c => c.Key >= from && c.Key < to).OrderBy(c => c.Key).Select(c => (c.Key, c.Value))];
    }

    private static bool IsAlgorithmTemp(TempBasal temp) => temp.Origin == TempBasalOrigin.Algorithm;

    private static bool GaveMore(TempBasal temp) =>
        temp.Rate is { } rate && temp.ScheduledRate is { } scheduled ? rate > scheduled : temp.Percent > 0;
}
