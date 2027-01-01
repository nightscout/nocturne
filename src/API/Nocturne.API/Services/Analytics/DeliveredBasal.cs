using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>The profile's basal schedule and the override scale factors over one window, as the fill reads them.</summary>
public sealed record ProfileBasalSchedule(IReadOnlyList<BasalSegment> Segments, IReadOnlyList<ScaleFactorInterval> Overrides);

/// <summary>
/// How a delivery gets the profile's basal schedule: read when time is left to it, and at most once however many
/// deliveries share this. A read of therapy settings is audited, so none is made that no figure needs.
/// </summary>
public sealed class BasalScheduleAccess
{
    private readonly Func<CancellationToken, Task<ProfileBasalSchedule?>> _read;
    private Task<ProfileBasalSchedule?>? _held;

    private BasalScheduleAccess(Func<CancellationToken, Task<ProfileBasalSchedule?>> read) => _read = read;

    /// <summary>
    /// As <see cref="NotReadable"/>, for a public share, which is told how much time was left to the schedule
    /// (<see cref="DeliveredBasal.ScheduleWithheldHours"/>).
    /// </summary>
    public static BasalScheduleAccess Withheld { get; } = From(_ => Task.FromResult<ProfileBasalSchedule?>(null));

    /// <summary>The caller may not read the schedule, so the time left to it is uncounted.</summary>
    public static BasalScheduleAccess NotReadable { get; } = From(_ => Task.FromResult<ProfileBasalSchedule?>(null));

    /// <summary>The schedule <paramref name="read"/> gives, over the window delivered or more; null when it is not known.</summary>
    public static BasalScheduleAccess From(Func<CancellationToken, Task<ProfileBasalSchedule?>> read) => new(read);

    internal Task<ProfileBasalSchedule?> ReadAsync(CancellationToken ct) => _held ??= _read(ct);
}

/// <summary>
/// The records basal delivery over a window is computed from, for <see cref="InsulinDeliveryReader.DeliverAsync"/>
/// over the window or any window inside it.
/// </summary>
/// <remarks>
/// They reach <see cref="StatisticsService.MaxBasalInjectionDuration"/> back from the window: a dose given that long
/// before can still be the basal in it, and the records before the window tell whether the person was on injections or
/// on a pump at its start.
/// </remarks>
public sealed class BasalRecords
{
    private readonly List<TempBasal> _temps;
    private readonly List<DateTime> _algorithmBoluses;
    private readonly List<BasalInjection> _injections;

    public BasalRecords(
        DateTime from,
        DateTime to,
        IEnumerable<TempBasal> tempBasals,
        IEnumerable<DateTime> algorithmBoluses,
        PumpSuspensions suspensions,
        IEnumerable<BasalInjection> injections)
    {
        (From, To, Suspensions) = (from, to, suspensions);
        var readStart = ReadStart(from);
        var injectionSpan = StatisticsService.BasalInjectionReadSpan(from, to);
        var tempBasalStart = StatisticsService.TempBasalReadStart(from);
        _temps = [.. tempBasals.Where(t => t.StartTimestamp >= readStart && t.StartTimestamp <= to)];
        _algorithmBoluses = [.. algorithmBoluses.Where(at => at >= readStart && at <= to)];
        _injections = [.. injections.Where(i => i.Timestamp >= injectionSpan.From && i.Timestamp <= injectionSpan.To)];
        TempBasals = [.. _temps.Where(t => t.StartTimestamp >= tempBasalStart)];
        InjectionsGiven = [.. _injections.Where(i => i.Timestamp >= from && i.Timestamp <= to)];
    }

    /// <summary>No record over <c>[from, to]</c>.</summary>
    public static BasalRecords None(DateTime from, DateTime to) => new(from, to, [], [], PumpSuspensions.None, []);

    public DateTime From { get; }

    public DateTime To { get; }

    /// <summary>The temp basals from <see cref="StatisticsService.TempBasalReadStart"/>, which can run in the window.</summary>
    public List<TempBasal> TempBasals { get; }

    public PumpSuspensions Suspensions { get; }

    /// <summary>Whether the profile's basal schedule was read to divide an extended bolus among <see cref="TempBasals"/>.</summary>
    public bool ScheduleRead { get; init; }

    /// <summary>The doses given in the window, for a total of units.</summary>
    public List<BasalInjection> InjectionsGiven { get; }

    /// <summary>The doses over <see cref="StatisticsService.BasalInjectionReadSpan"/> of the window.</summary>
    internal IReadOnlyList<BasalInjection> InjectionsToReadRatesFrom => _injections;

    internal static DateTime ReadStart(DateTime from) => StatisticsService.BasalInjectionReadSpan(from, from).From;

    /// <summary>The records a read of <c>[from, to]</c>, inside this window, holds.</summary>
    public BasalRecords Within(DateTime from, DateTime to) =>
        from == From && to == To ? this : new(from, to, _temps, _algorithmBoluses, Suspensions, _injections) { ScheduleRead = ScheduleRead };

    /// <summary>The basal delivered from the window's start to <paramref name="untilMills"/>.</summary>
    internal async Task<DeliveredBasal> DeliverAsync(BasalScheduleAccess schedule, long untilMills, CancellationToken ct)
    {
        var window = IntervalSet.Of(From.ToMills(), untilMills);
        var recorded = StatisticsService.DeliveredWithin(TempBasals, Suspensions, From, untilMills);
        var (onInjections, unknown) = BasalRoute(window, untilMills);
        var gaps = window.Subtract(TimeOf(recorded));
        var rateNotRecorded = TimeOf(recorded.Where(p => p.DeliveredRate() is null));
        var uncounted = gaps.Intersect(unknown).Union(rateNotRecorded);

        var leftToSchedule = gaps.Subtract(onInjections).Subtract(unknown);
        var needsSchedule = leftToSchedule.Union(rateNotRecorded);
        var profile = needsSchedule.IsEmpty ? null : await schedule.ReadAsync(ct);
        List<TempBasal> fill = profile is null ? [] : Fill(leftToSchedule, profile);
        var withoutSchedule = profile is null || (profile.Segments.Count == 0 && !HoldsAPumpRecord)
            ? IntervalSet.Empty
            : needsSchedule.Subtract(IntervalSet.Of(profile.Segments.Select(s => new MillsInterval(s.StartMills, s.EndMills))));

        return new DeliveredBasal(
            this,
            recorded,
            fill,
            window,
            onInjections,
            uncounted.Union(leftToSchedule.Subtract(TimeOf(fill))),
            withoutSchedule,
            ReferenceEquals(schedule, BasalScheduleAccess.Withheld) ? needsSchedule : IntervalSet.Empty,
            [.. _algorithmBoluses.Select(at => at.ToMills()).Order()],
            [.. Doses().Order()],
            scheduleRead: ScheduleRead || profile is not null);
    }

    /// <summary>
    /// Whether a record read shows a pump: a person on none has no basal schedule to miss. <see cref="Suspensions"/>
    /// can hold those of a longer read (<see cref="Within"/>), so one counts when it changed or ran from
    /// <see cref="ReadStart"/> to the window's end.
    /// </summary>
    internal bool HoldsAPumpRecord =>
        _temps.Count > 0 || _algorithmBoluses.Count > 0 || SuspensionChanges(To.ToMills() + 1).Any()
        || Suspensions.Until(To.ToMills()).Any(s => s.EndMills > ReadStart(From).ToMills());

    private IEnumerable<long> SuspensionChanges(long beforeMills)
    {
        var readStart = ReadStart(From).ToMills();
        return Suspensions.RecordedChanges.Where(at => at >= readStart && at < beforeMills);
    }

    /// <summary>
    /// When the basal was injections, and when no record tells what it was. The rest of the window is a pump's, which
    /// runs its schedule wherever it reports nothing.
    /// </summary>
    /// <remarks>
    /// The latest dose or pump record before an instant decides, a dose for no longer than
    /// <see cref="StatisticsService.MaxBasalInjectionDuration"/>. Before the first of them, the first decides: a dose, in
    /// the window or after it, leaves the time it could have followed another dose in, that same duration, unknown, and
    /// the time before that a pump's, so a longer read judges an instant as a shorter one does. Pump records are read
    /// only to the window's end, so one between the window and a dose after it is not seen. With no dose read, the
    /// whole window is a pump's. A temp basal or an algorithm bolus makes the pump a closed loop, whose uploads may start
    /// later than its use, so its time before the first of them is unknown. An extended bolus given beside the basal shows a
    /// pump, and not a loop. A temp basal's end and a suspension's
    /// inferred end are not pump records.
    /// </remarks>
    private (IntervalSet OnInjections, IntervalSet Unknown) BasalRoute(IntervalSet window, long untilMills)
    {
        var extendedBoluses = _temps.Where(t => t.ExtendedBolusRate is not null).Select(t => t.StartMills).Where(at => at < untilMills);
        var loop = _temps.Where(t => t.ExtendedBolusRate is null).Select(t => t.StartMills)
            .Concat(_algorithmBoluses.Select(at => at.ToMills()))
            .Where(at => at < untilMills)
            .ToList();
        var beforeLoop = loop.Count == 0 ? IntervalSet.Empty : IntervalSet.Of(From.ToMills(), loop.Min());
        var pump = loop
            .Concat(extendedBoluses)
            .Concat(SuspensionChanges(untilMills))
            .ToList();
        var doses = Doses().Where(at => at < untilMills).ToHashSet();
        if (doses.Count == 0)
            return (IntervalSet.Empty,
                pump.Count == 0 && Doses().Any() ? IntervalSet.Of([BeforeFirst(Doses().Min())]).Intersect(window) : beforeLoop);

        var evidence = doses
            .Concat(pump)
            .Distinct()
            .Order()
            .ToList();
        var injected = new List<MillsInterval>();
        var unknown = new List<MillsInterval>();
        if (doses.Contains(evidence[0]))
            unknown.Add(BeforeFirst(evidence[0]));
        for (var i = 0; i < evidence.Count; i++)
        {
            var at = evidence[i];
            if (!doses.Contains(at))
                continue;
            var next = i + 1 < evidence.Count ? evidence[i + 1] : untilMills;
            var stale = Math.Min(next, at + LongestDoseMills);
            injected.Add(new MillsInterval(at, stale));
            unknown.Add(new MillsInterval(stale, next));
        }

        var onInjections = IntervalSet.Of(injected).Intersect(window);
        return (onInjections, IntervalSet.Of(unknown).Union(beforeLoop.Subtract(onInjections)).Intersect(window));

        static MillsInterval BeforeFirst(long dose) => new(dose - LongestDoseMills, dose);
    }

    private static long LongestDoseMills => (long)StatisticsService.MaxBasalInjectionDuration.TotalMilliseconds;

    private IEnumerable<long> Doses() => _injections.Where(i => i.Units > 0).Select(i => i.Mills);

    /// <summary>One <see cref="TempBasalOrigin.Scheduled"/> temp basal per step of the schedule over <paramref name="time"/>.</summary>
    private static List<TempBasal> Fill(IntervalSet time, ProfileBasalSchedule profile)
    {
        var pieces = new List<TempBasal>();
        foreach (var step in new ScheduledBasal(profile.Segments, profile.Overrides).Segments([]))
        {
            time.ForEachOverlap(step.Start, step.End, (start, end) => pieces.Add(new TempBasal
            {
                StartTimestamp = start.ToUtcDateTime(),
                EndTimestamp = end.ToUtcDateTime(),
                Rate = step.Rate,
                Origin = TempBasalOrigin.Scheduled,
                Device = StatisticsService.ScheduledBasalFillDevice,
            }));
        }

        return pieces;
    }

    internal static IntervalSet TimeOf(IEnumerable<TempBasal> pieces) =>
        IntervalSet.Of(pieces.Select(p => new MillsInterval(p.StartMills, p.EndMills!.Value)));
}

/// <summary>
/// The basal delivered over a window, up to now, and whether it is all of it. A total reads
/// <see cref="TempBasals"/> and <see cref="InjectionsGiven"/>; a rate reads <see cref="TempBasals"/> and
/// <see cref="InjectionsReaching"/>.
/// </summary>
public sealed class DeliveredBasal
{
    private readonly BasalRecords _records;
    private readonly IntervalSet _window;
    private readonly IntervalSet _pump;
    private readonly IntervalSet _recorded;
    private readonly IntervalSet _onInjections;
    private readonly IntervalSet _uncounted;
    private readonly IntervalSet _withoutSchedule;
    private readonly IntervalSet _scheduleWithheld;
    private readonly long[] _algorithmBoluses;
    private readonly long[] _doses;

    internal DeliveredBasal(
        BasalRecords records,
        List<TempBasal> recorded,
        List<TempBasal> fill,
        IntervalSet window,
        IntervalSet onInjections,
        IntervalSet uncounted,
        IntervalSet withoutSchedule,
        IntervalSet scheduleWithheld,
        long[] algorithmBoluses,
        long[] doses,
        bool scheduleRead)
    {
        _records = records;
        _window = window;
        _onInjections = onInjections;
        _uncounted = uncounted;
        _withoutSchedule = withoutSchedule;
        _scheduleWithheld = scheduleWithheld;
        _algorithmBoluses = algorithmBoluses;
        _doses = doses;
        _recorded = BasalRecords.TimeOf(recorded);
        Fill = fill;
        ScheduleRead = scheduleRead;
        TempBasals = [.. records.TempBasals, .. fill];
        Pieces = [.. recorded, .. fill];
        _pump = BasalRecords.TimeOf(Pieces.Where(p => p.Origin != TempBasalOrigin.Suspended));
    }

    /// <summary>The temp basal records and <see cref="Fill"/>, for a calculation that takes records.</summary>
    public List<TempBasal> TempBasals { get; }

    public PumpSuspensions Suspensions => _records.Suspensions;

    /// <summary>The doses given in the window.</summary>
    public List<BasalInjection> InjectionsGiven => _records.InjectionsGiven;

    /// <summary>The doses to read rates from (<see cref="StatisticsService.BasalInjectionReadSpan"/>).</summary>
    public IReadOnlyList<BasalInjection> InjectionsReaching => _records.InjectionsToReadRatesFrom;

    /// <summary>The schedule over the time a pump reported nothing.</summary>
    public IReadOnlyList<TempBasal> Fill { get; }

    /// <summary><see cref="TempBasals"/> as delivered, each piece cut to the window.</summary>
    public IReadOnlyList<TempBasal> Pieces { get; }

    /// <summary>How much of the window has basal that is not known, so that no total counts it.</summary>
    public TimeSpan UncountedTime => TimeSpan.FromMilliseconds(_uncounted.TotalMs);

    /// <summary><see cref="ScheduleMissingHoursWithin"/> over the whole window.</summary>
    public double ScheduleMissingHours => HoursOf(_withoutSchedule);

    /// <summary>
    /// How many hours of <c>[fromMills, toMills)</c> had basal only a schedule could tell, and no schedule in force, to
    /// one decimal. Zero when the schedule was not read, since the caller cannot tell whether there is one, and when
    /// neither a pump record nor a schedule was found, since the person may have no pump.
    /// </summary>
    public double ScheduleMissingHoursWithin(long fromMills, long toMills) =>
        HoursOf(_withoutSchedule.Intersect(IntervalSet.Of(fromMills, toMills)));

    /// <summary><see cref="ScheduleWithheldHoursWithin"/> over the whole window.</summary>
    public double ScheduleWithheldHours => HoursOf(_scheduleWithheld);

    /// <summary>
    /// How many hours of <c>[fromMills, toMills)</c> had basal only the schedule could tell, for a reader the schedule
    /// is withheld from, to one decimal. It goes by the records alone, so it does not tell whether there is a schedule.
    /// </summary>
    public double ScheduleWithheldHoursWithin(long fromMills, long toMills) =>
        HoursOf(_scheduleWithheld.Intersect(IntervalSet.Of(fromMills, toMills)));

    private static double HoursOf(IntervalSet time) =>
        ScaledRounding.Round(TimeSpan.FromMilliseconds(time.TotalMs).TotalHours, 1);

    /// <summary>Whether the profile's basal schedule was read, for the time left to it or for <see cref="BasalRecords.ScheduleRead"/>.</summary>
    public bool ScheduleRead { get; }

    /// <summary>Whether a basal total over the window is not exact (<see cref="IsEstimatedWithin"/>).</summary>
    public bool IsEstimated => _window.Intervals.Any(w => IsEstimatedWithin(w.Start, w.End));

    /// <summary>
    /// Whether a basal total over <c>[fromMills, toMills)</c> of the window is not exact: some of its time is
    /// uncounted, or it holds time on injections and either a pump delivery too, or no dose, so that the units given in
    /// it are not the basal the person had.
    /// </summary>
    public bool IsEstimatedWithin(long fromMills, long toMills)
    {
        if (_uncounted.Overlaps(fromMills, toMills))
            return true;
        return _onInjections.Overlaps(fromMills, toMills)
            && (_pump.Overlaps(fromMills, toMills)
                || AnyWithin(_algorithmBoluses, fromMills, toMills)
                || !AnyWithin(_doses, fromMills, toMills));
    }

    /// <summary>
    /// Whether <c>[fromMills, toMills)</c> of the window holds a temp basal, a suspension, a basal injection or an
    /// algorithm bolus, and not only the schedule.
    /// </summary>
    internal bool RecordedWithin(long fromMills, long toMills) =>
        _recorded.Overlaps(fromMills, toMills)
        || AnyWithin(_doses, fromMills, toMills)
        || AnyWithin(_algorithmBoluses, fromMills, toMills);

    private static bool AnyWithin(long[] ascending, long from, long to)
    {
        var index = Array.BinarySearch(ascending, from);
        if (index < 0)
            index = ~index;
        return index < ascending.Length && ascending[index] < to;
    }
}

/// <summary>What left the pump as basal, for <see cref="InsulinDeliveryReader.PumpDeliveredAsync"/>.</summary>
/// <param name="BasalUnits">The basal delivered, the schedule included.</param>
/// <param name="UncountedTime">How much of the window has basal that is not known, so is not in <paramref name="BasalUnits"/>.</param>
/// <param name="TempBasalsRead">How many temp basals were read, to compare with the limit given.</param>
/// <param name="ExtendedBoluses">The extended boluses <paramref name="BasalUnits"/> leaves to the boluses.</param>
public sealed record PumpDelivered(
    double BasalUnits, TimeSpan UncountedTime, int TempBasalsRead, ExtendedBolusCopies ExtendedBoluses);
