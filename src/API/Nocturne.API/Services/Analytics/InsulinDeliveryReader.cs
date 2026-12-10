using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>The insulin records of a read; <see cref="Suspensions"/> cover the time <see cref="TempBasals"/> were read over.</summary>
public readonly record struct InsulinRecords(
    List<Bolus> ManualBoluses,
    List<Bolus> AlgorithmBoluses,
    List<TempBasal> TempBasals,
    PumpSuspensions Suspensions,
    List<BasalInjection> BasalInjections);

/// <summary>What <see cref="InsulinDeliveryReader.ScheduledBasalFillAsync"/> adds to a pump's reported basal.</summary>
/// <param name="Pieces">The schedule over the time no reported delivery covers.</param>
/// <param name="UncountedTime">
/// How much of that time has no schedule either, so the basal the pump delivered then is not counted.
/// </param>
/// <param name="ScheduleRead">Whether the profile's basal schedule was read to make the fill.</param>
public sealed record ScheduledBasalFill(List<TempBasal> Pieces, TimeSpan UncountedTime, bool ScheduleRead = true)
{
    /// <summary>A fill that reads no schedule, adds nothing and leaves nothing uncounted.</summary>
    public static ScheduledBasalFill None => new([], TimeSpan.Zero, ScheduleRead: false);

    /// <summary>Whether any time is <see cref="UncountedTime"/>.</summary>
    public bool Uncounted => UncountedTime > TimeSpan.Zero;

    /// <summary>
    /// <paramref name="tempBasals"/> and the fill's pieces, as one list: the temp basals a basal total is computed over.
    /// </summary>
    public List<TempBasal> AddedTo(IEnumerable<TempBasal> tempBasals) => [.. tempBasals, .. Pieces];
}

/// <summary>The profile's basal schedule and the override scale factors over one window, as the fill reads them.</summary>
public sealed record ProfileBasalSchedule(IReadOnlyList<BasalSegment> Segments, IReadOnlyList<ScaleFactorInterval> Overrides);

/// <summary>The records <see cref="InsulinDeliveryReader.Calculate"/> computes the insulin delivery figures from.</summary>
public sealed record InsulinDeliveryRecords(InsulinRecords Insulin, List<CarbIntake> Carbs)
{
    public int Count =>
        Insulin.ManualBoluses.Count + Insulin.AlgorithmBoluses.Count + Insulin.TempBasals.Count
        + Insulin.BasalInjections.Count + Carbs.Count;
}

/// <summary>
/// The manual boluses and carb intakes of one window, started once so the readers that need both
/// (<see cref="RangeAnalyticsReader"/> and <see cref="InsulinDeliveryReader"/>) share one read.
/// </summary>
public sealed record TreatmentRangeReads(
    Task<IEnumerable<Bolus>> ManualBoluses,
    Task<IEnumerable<CarbIntake>> Carbs)
{
    public static TreatmentRangeReads Start(
        IBolusRepository bolusRepository,
        ICarbIntakeRepository carbIntakeRepository,
        DateTime from,
        DateTime to,
        CancellationToken ct) =>
        new(
            bolusRepository.GetAsync(from, to, null, null, int.MaxValue, descending: false, kind: BolusKind.Manual, ct: ct),
            carbIntakeRepository.GetAsync(from, to, null, null, int.MaxValue, descending: false, ct: ct));
}

/// <summary>
/// <see cref="IStatisticsService.CalculateInsulinDeliveryStatistics"/> and its inputs, with the
/// manual boluses behind <see cref="InsulinDeliveryStatistics.ManualBolus"/>.
/// </summary>
public sealed record InsulinDeliveryRead(InsulinDeliveryStatistics Statistics, List<Bolus> ManualBoluses);

/// <summary>
/// Reads the insulin records of a window (boluses, temp basals, basal injections) and the profile
/// basal schedule that stands in where a temp basal has no scheduled rate, and assembles
/// <see cref="InsulinDeliveryStatistics"/> from them.
/// </summary>
public sealed class InsulinDeliveryReader(
    IBolusRepository bolusRepository,
    ICarbIntakeRepository carbIntakeRepository,
    ITempBasalRepository tempBasalRepository,
    IBasalInjectionRepository basalInjectionRepository,
    IStateSpanRepository stateSpanRepository,
    IBasalSegmentService basalSegments,
    IStatisticsService statisticsService,
    TimeProvider timeProvider)
{
    /// <remarks>
    /// Every collection is read uncapped. An AID pump writes a TempBasal and often an SMB every
    /// ~5 minutes, so any fixed limit truncates a multi-month window to its oldest records and
    /// understates every total computed from it.
    /// <paramref name="alongside"/> holds reads the caller started before calling, joined into the
    /// same <see cref="Task.WhenAll(Task[])"/> so a failure here still observes them.
    /// <see cref="InsulinRecords.BasalInjections"/> holds the doses given in the window, for totals.
    /// </remarks>
    public Task<InsulinRecords> ReadRecordsAsync(
        DateTime from, DateTime to, CancellationToken ct, params Task[] alongside) =>
        ReadRecordsCoreAsync(
            from,
            to,
            ReadManualBolusesAsync(from, to, ct),
            ReadBasalInjectionsGivenAsync(from, to, ct),
            ct,
            alongside);

    /// <summary>
    /// As <see cref="ReadRecordsAsync"/>, with <see cref="InsulinRecords.BasalInjections"/> read by
    /// <see cref="ReadBasalInjectionsAsync"/>, for a reader of basal rates.
    /// </summary>
    public Task<InsulinRecords> ReadRecordsForRatesAsync(
        DateTime from, DateTime to, CancellationToken ct, params Task[] alongside) =>
        ReadRecordsCoreAsync(
            from,
            to,
            ReadManualBolusesAsync(from, to, ct),
            ReadBasalInjectionsAsync(from, to, ct),
            ct,
            alongside);

    /// <summary>
    /// The basal injections over <see cref="StatisticsService.BasalInjectionReadSpan"/> of the window,
    /// for <see cref="StatisticsService.BasalInjectionPieces"/>.
    /// </summary>
    public Task<IEnumerable<BasalInjection>> ReadBasalInjectionsAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        var span = StatisticsService.BasalInjectionReadSpan(from, to);
        return basalInjectionRepository.GetAsync(span.From, span.To, null, null, int.MaxValue, 0, false, ct);
    }

    /// <remarks>
    /// Reads from <see cref="StatisticsService.TempBasalReadStart"/>, not the window start: the
    /// repository windows on a temp's start, and one begun before the window can still be running in
    /// it. <see cref="StatisticsService.DeliveredWithin"/> cuts each to the window.
    /// </remarks>
    public Task<IEnumerable<TempBasal>> ReadTempBasalsAsync(DateTime from, DateTime to, CancellationToken ct) =>
        ReadTempBasalsAsync(tempBasalRepository, from, to, ct);

    /// <inheritdoc cref="StatisticsService.ReadPumpSuspensionsAsync"/>
    public Task<PumpSuspensions> ReadPumpSuspensionsAsync(DateTime windowStart, DateTime to, CancellationToken ct) =>
        StatisticsService.ReadPumpSuspensionsAsync(
            stateSpanRepository, tempBasalRepository, bolusRepository, windowStart, to, ct);

    /// <summary>
    /// The <paramref name="spans"/> that are not ended by <paramref name="now"/> (<see cref="PumpSuspensions.EndOf"/>):
    /// a suspension still open at its first later delivery, or at its cap, is not a pump still suspended.
    /// Reads the suspensions only when a span is an open one.
    /// </summary>
    public async Task<List<StateSpan>> InEffectAsync(
        IEnumerable<StateSpan> spans, DateTime now, CancellationToken ct)
    {
        var kept = spans.ToList();
        if (!PumpSuspensions.Of(kept).ResumeWindows.Any())
            return kept;
        var suspensions = await ReadPumpSuspensionsAsync(now, now, ct);
        var nowMills = now.ToMills();
        return [.. kept.Where(s => suspensions.EndOf(s, nowMills) is not { } end || end > nowMills)];
    }

    /// <inheritdoc cref="ReadTempBasalsAsync(DateTime, DateTime, CancellationToken)"/>
    public static Task<IEnumerable<TempBasal>> ReadTempBasalsAsync(
        ITempBasalRepository repository, DateTime from, DateTime to, CancellationToken ct) =>
        repository.GetAsync(
            StatisticsService.TempBasalReadStart(from), to, null, null, int.MaxValue, descending: false, ct: ct);

    /// <summary>
    /// <paramref name="profile"/> under the override scale factors over <c>[from, to]</c>, read with
    /// <see cref="ScheduledBasal.OverridesAsync"/> unless the caller passes <paramref name="overrides"/>.
    /// </summary>
    public static async Task<ScheduledBasal> ScheduledBasalAsync(
        IStateSpanRepository stateSpans,
        IEnumerable<BasalSegment> profile,
        long from,
        long to,
        CancellationToken ct,
        IEnumerable<ScaleFactorInterval>? overrides = null) =>
        new(profile, overrides ?? await ScheduledBasal.OverridesAsync(stateSpans, from, to, ct));

    /// <summary>
    /// One <see cref="TempBasalOrigin.Scheduled"/> temp basal per step of <see cref="ScheduledBasal"/> over
    /// <c>[startUtc, endUtc]</c>, for the time no piece <see cref="StatisticsService.DeliveredWithin"/> reads
    /// from <paramref name="tempBasals"/> and <paramref name="suspensions"/> covers: a pump runs its schedule
    /// wherever it reports no temp basal, and a closed loop that uploads only its temps leaves the time between
    /// them to the schedule. <paramref name="untilMills"/> bounds a record or a suspension still open. The
    /// schedule is the profile's, read by <see cref="ReadProfileBasalSegmentsAsync"/> unless the caller passes
    /// <paramref name="profileSegments"/>, under the override scale factors, which the caller may pass as
    /// <paramref name="overrides"/>; a schedule read over more than the window is cut to it.
    /// </summary>
    /// <remarks>
    /// When <paramref name="tempBasals"/> or <paramref name="algorithmBoluses"/> hold a record, the pump is a
    /// closed loop, and the window's time before the first of them is neither filled nor
    /// <see cref="ScheduledBasalFill.Uncounted"/>: it may predate the loop's uploads, and a schedule over it
    /// would be history no record shows. A temp read from before the window shows the loop was uploading, so the
    /// bound is then the window's start.
    /// </remarks>
    public async Task<ScheduledBasalFill> ScheduledBasalFillAsync(
        IEnumerable<TempBasal> tempBasals,
        IEnumerable<Bolus> algorithmBoluses,
        PumpSuspensions suspensions,
        DateTime startUtc,
        DateTime endUtc,
        long untilMills,
        CancellationToken ct,
        IReadOnlyList<BasalSegment>? profileSegments = null,
        IReadOnlyList<ScaleFactorInterval>? overrides = null)
    {
        var (startMills, endMills) = (startUtc.ToMills(), endUtc.ToMills());
        var scheduled = await ScheduledBasalAsync(
            stateSpanRepository,
            profileSegments ?? await ReadProfileBasalSegmentsAsync(startUtc, endUtc, ct),
            startMills,
            endMills,
            ct,
            overrides);
        var firstLoopRecord = tempBasals.Select(t => t.StartMills)
            .Concat(algorithmBoluses.Select(b => b.Mills))
            .DefaultIfEmpty(startMills)
            .Min();
        var covered = IntervalSet.Of(StatisticsService.DeliveredWithin(tempBasals, suspensions, startUtc, untilMills)
            .Select(p => new MillsInterval(p.StartMills, p.EndMills!.Value)))
            .Union(IntervalSet.Of(startMills, firstLoopRecord));
        var pieces = new List<TempBasal>();
        var steps = new List<MillsInterval>();
        foreach (var step in scheduled.Segments([]))
        {
            steps.Add(new MillsInterval(step.Start, step.End));
            covered.ForEachGap(Math.Max(step.Start, startMills), Math.Min(step.End, endMills), (start, end) => pieces.Add(new TempBasal
            {
                StartTimestamp = start.ToUtcDateTime(),
                EndTimestamp = end.ToUtcDateTime(),
                Rate = step.Rate,
                Origin = TempBasalOrigin.Scheduled,
                Device = StatisticsService.ScheduledBasalFillDevice,
            }));
        }

        var uncountedMills = 0L;
        covered.Union(IntervalSet.Of(steps))
            .ForEachGap(startMills, Math.Min(endMills, untilMills), (start, end) => uncountedMills += end - start);
        return new ScheduledBasalFill(pieces, TimeSpan.FromMilliseconds(uncountedMills));
    }

    /// <summary>
    /// <see cref="ScheduledBasalFillAsync"/> over <c>[startUtc, endUtc]</c> up to now, unless <paramref name="recordedBasal"/>
    /// holds an injection that reaches the window. A profile baseline on top of MDI injections would double-count the day's
    /// coverage, so the fill is then empty and not <see cref="ScheduledBasalFill.Uncounted"/>. The rule every basal total
    /// shares: a caller totals <see cref="ScheduledBasalFill.AddedTo"/> its temp basals.
    /// </summary>
    /// <remarks>
    /// <paramref name="recordedBasal"/> is basal delivered by a route other than temp basals. Time with no schedule is
    /// left <see cref="ScheduledBasalFill.Uncounted"/>, and the total is then not exact. <paramref name="profileSegments"/>
    /// and <paramref name="overrides"/> are the schedule and the override scale factors when the caller already read them.
    /// </remarks>
    public async Task<ScheduledBasalFill> ScheduledBasalFillUnlessInjectedAsync(
        IEnumerable<TempBasal> tempBasals,
        IEnumerable<Bolus> algorithmBoluses,
        PumpSuspensions suspensions,
        DateTime startUtc,
        DateTime endUtc,
        IReadOnlyCollection<BasalInjection> recordedBasal,
        CancellationToken ct,
        IReadOnlyList<BasalSegment>? profileSegments = null,
        IReadOnlyList<ScaleFactorInterval>? overrides = null)
    {
        var untilMills = UntilMills(endUtc);
        return InjectionsReach(recordedBasal, startUtc, untilMills)
            ? ScheduledBasalFill.None
            : await ScheduledBasalFillAsync(
                tempBasals, algorithmBoluses, suspensions, startUtc, endUtc, untilMills, ct, profileSegments, overrides);
    }

    /// <summary>Whether a dose of <paramref name="basalInjections"/> runs inside the window from <paramref name="startUtc"/> to <paramref name="untilMills"/>.</summary>
    public static bool InjectionsReach(IEnumerable<BasalInjection> basalInjections, DateTime startUtc, long untilMills) =>
        StatisticsService.BasalInjectionsDeliveredWithin(basalInjections, startUtc, untilMills).Count > 0;

    /// <summary>Whether a dose of <paramref name="basalInjections"/> runs inside the window up to now, so <see cref="ScheduledBasalFillUnlessInjectedAsync"/> fills nothing.</summary>
    public bool InjectionsReachWindow(IEnumerable<BasalInjection> basalInjections, DateTime startUtc, DateTime endUtc) =>
        InjectionsReach(basalInjections, startUtc, UntilMills(endUtc));

    private long UntilMills(DateTime endUtc) => StatisticsService.UntilMills(endUtc, timeProvider.GetUtcNow());

    /// <summary>Reads the profile's basal schedule over the window, as <see cref="IBasalSegmentService"/> gives it.</summary>
    public async Task<IReadOnlyList<BasalSegment>> ReadProfileBasalSegmentsAsync(
        DateTime startUtc, DateTime endUtc, CancellationToken ct) =>
        await basalSegments.GetSegmentsAsync(startUtc.ToMills(), endUtc.ToMills(), ct).ToListAsync(ct);

    /// <summary>
    /// Fills <see cref="TempBasal.ScheduledRate"/> from <see cref="ScheduledBasal"/> at each
    /// temp's start, for records that have none. Legacy-sourced temps arrive with a null rate and
    /// <see cref="IStatisticsService.CalculateBasalAnalysis"/> can only classify a temp as high or
    /// low against it. Scheduled-origin records are the profile baseline itself and are skipped.
    /// The schedule is <paramref name="schedule"/> when the caller already read it over
    /// <see cref="ReadBasalScheduleAsync"/> from <see cref="StatisticsService.TempBasalReadStart"/>, which is where it
    /// is read otherwise, since the temps begin that far before the window.
    /// </summary>
    public async Task FillMissingScheduledRatesAsync(
        IList<TempBasal> tempBasals, DateTime startUtc, DateTime endUtc, CancellationToken ct, ProfileBasalSchedule? schedule = null)
    {
        var unfilled = tempBasals.Where(MissesScheduledRate).ToList();
        if (unfilled.Count == 0)
            return;

        schedule ??= await ReadBasalScheduleAsync(StatisticsService.TempBasalReadStart(startUtc), endUtc, ct);
        var scheduled = new ScheduledBasal(schedule.Segments, schedule.Overrides);
        foreach (var tb in unfilled)
            tb.ScheduledRate = scheduled.At(tb.StartMills);
    }

    private static bool MissesScheduledRate(TempBasal tempBasal) =>
        !tempBasal.ScheduledRate.HasValue && tempBasal.Origin != TempBasalOrigin.Scheduled;

    /// <summary>The profile's basal schedule and the override scale factors over <c>[startUtc, endUtc]</c>.</summary>
    public async Task<ProfileBasalSchedule> ReadBasalScheduleAsync(DateTime startUtc, DateTime endUtc, CancellationToken ct) =>
        new(
            await ReadProfileBasalSegmentsAsync(startUtc, endUtc, ct),
            await ScheduledBasal.OverridesAsync(stateSpanRepository, startUtc.ToMills(), endUtc.ToMills(), ct));

    /// <remarks>
    /// <paramref name="treatments"/> holds the window's manual boluses and carbs when the caller has
    /// already started them for another reader; they are read here when <c>null</c>.
    /// <see cref="FillMissingScheduledRatesAsync"/> reads the profile's basal schedule and the override spans for the
    /// split of <see cref="InsulinDeliveryStatistics.TotalBasal"/> into scheduled and additional basal, and
    /// <see cref="ScheduledBasalFillUnlessInjectedAsync"/> adds the schedule over the time no delivery covers to that
    /// total. A caller that serves neither part, and may not read therapy settings, computes over
    /// <see cref="ReadDeliveryRecordsAsync(DateTime, DateTime, CancellationToken)"/> with <see cref="Calculate"/>,
    /// which leaves the fill out and says the basal total is not exact.
    /// </remarks>
    public async Task<InsulinDeliveryRead> ReadAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken ct,
        TreatmentRangeReads? treatments = null)
    {
        var startDt = DateTime.SpecifyKind(startDate, DateTimeKind.Utc);
        var endDt = DateTime.SpecifyKind(endDate, DateTimeKind.Utc);

        treatments ??= TreatmentRangeReads.Start(bolusRepository, carbIntakeRepository, startDt, endDt, ct);

        var records = await ReadDeliveryRecordsAsync(startDt, endDt, treatments, ct);
        var insulin = records.Insulin;
        var schedule = insulin.TempBasals.Any(MissesScheduledRate) || !InjectionsReach(insulin.BasalInjections, startDt, UntilMills(endDt))
            ? await ReadBasalScheduleAsync(StatisticsService.TempBasalReadStart(startDt), endDt, ct)
            : null;
        await FillMissingScheduledRatesAsync(insulin.TempBasals, startDt, endDt, ct, schedule);
        var fill = await ScheduledBasalFillUnlessInjectedAsync(
            insulin.TempBasals, insulin.AlgorithmBoluses, insulin.Suspensions, startDt, endDt, insulin.BasalInjections, ct,
            schedule?.Segments, schedule?.Overrides);

        return new InsulinDeliveryRead(Calculate(records, startDate, endDate, fill), insulin.ManualBoluses);
    }

    /// <summary>
    /// The records <see cref="ReadAsync"/> computes its figures from, read as it reads them, every collection uncapped.
    /// Basal injections are those given in the window.
    /// </summary>
    public Task<InsulinDeliveryRecords> ReadDeliveryRecordsAsync(DateTime startUtc, DateTime endUtc, CancellationToken ct) =>
        ReadDeliveryRecordsAsync(startUtc, endUtc, TreatmentRangeReads.Start(bolusRepository, carbIntakeRepository, startUtc, endUtc, ct), ct);

    /// <summary>
    /// <see cref="IStatisticsService.CalculateInsulinDeliveryStatistics"/> over <paramref name="records"/>, a temp basal
    /// still running counted up to now.
    /// </summary>
    /// <param name="records">The records to compute over.</param>
    /// <param name="startDate">Start of the window.</param>
    /// <param name="endDate">End of the window.</param>
    /// <param name="fill">
    /// The fill whose pieces join the temp basals, and whose <see cref="ScheduledBasalFill.Uncounted"/> sets
    /// <see cref="InsulinDeliveryStatistics.IsBasalEstimated"/>. Null when the schedule was not read: the basal total is
    /// then not exact, unless injections give it.
    /// </param>
    public InsulinDeliveryStatistics Calculate(
        InsulinDeliveryRecords records, DateTime startDate, DateTime endDate, ScheduledBasalFill? fill = null)
    {
        var untilMills = UntilMills(DateTime.SpecifyKind(endDate, DateTimeKind.Utc));
        var statistics = statisticsService.CalculateInsulinDeliveryStatistics(
            records.Insulin.ManualBoluses,
            records.Insulin.AlgorithmBoluses,
            fill?.AddedTo(records.Insulin.TempBasals) ?? records.Insulin.TempBasals,
            records.Insulin.Suspensions,
            records.Carbs,
            startDate,
            endDate,
            untilMills,
            records.Insulin.BasalInjections);
        statistics.IsBasalEstimated = IsBasalEstimated(fill, records.Insulin.BasalInjections, startDate, endDate);
        return statistics;
    }

    /// <summary>
    /// Whether a basal total over <c>[startDate, endDate]</c> is not exact: the <paramref name="fill"/> left time with no
    /// schedule uncounted, or there is none because the schedule was not read and no injection gives the basal.
    /// </summary>
    public bool IsBasalEstimated(
        ScheduledBasalFill? fill, IEnumerable<BasalInjection> basalInjections, DateTime startDate, DateTime endDate) =>
        fill?.Uncounted
        ?? !InjectionsReach(
            basalInjections,
            DateTime.SpecifyKind(startDate, DateTimeKind.Utc),
            UntilMills(DateTime.SpecifyKind(endDate, DateTimeKind.Utc)));

    private async Task<InsulinDeliveryRecords> ReadDeliveryRecordsAsync(
        DateTime startUtc, DateTime endUtc, TreatmentRangeReads treatments, CancellationToken ct)
    {
        var insulin = await ReadRecordsCoreAsync(
            startUtc, endUtc, treatments.ManualBoluses, ReadBasalInjectionsGivenAsync(startUtc, endUtc, ct), ct, treatments.Carbs);
        return new InsulinDeliveryRecords(insulin, (await treatments.Carbs).ToList());
    }

    /// <summary>The algorithm boluses of the window, uncapped.</summary>
    public Task<IEnumerable<Bolus>> ReadAlgorithmBolusesAsync(DateTime from, DateTime to, CancellationToken ct) =>
        bolusRepository.GetAsync(from, to, null, null, int.MaxValue, descending: false, kind: BolusKind.Algorithm, ct: ct);

    private Task<IEnumerable<Bolus>> ReadManualBolusesAsync(DateTime from, DateTime to, CancellationToken ct) =>
        bolusRepository.GetAsync(from, to, null, null, int.MaxValue, descending: false, kind: BolusKind.Manual, ct: ct);

    private Task<IEnumerable<BasalInjection>> ReadBasalInjectionsGivenAsync(DateTime from, DateTime to, CancellationToken ct) =>
        basalInjectionRepository.GetAsync(from, to, null, null, int.MaxValue, 0, false, ct);

    private async Task<InsulinRecords> ReadRecordsCoreAsync(
        DateTime from,
        DateTime to,
        Task<IEnumerable<Bolus>> manualTask,
        Task<IEnumerable<BasalInjection>> injectionTask,
        CancellationToken ct,
        params Task[] alongside)
    {
        var algorithmTask = ReadAlgorithmBolusesAsync(from, to, ct);
        var tempBasalTask = ReadTempBasalsAsync(from, to, ct);
        var suspensionTask = ReadPumpSuspensionsAsync(from, to, ct);

        await Task.WhenAll([manualTask, algorithmTask, tempBasalTask, suspensionTask, injectionTask, .. alongside]);

        return new InsulinRecords(
            (await manualTask).ToList(),
            (await algorithmTask).ToList(),
            (await tempBasalTask).ToList(),
            await suspensionTask,
            (await injectionTask).ToList());
    }
}
