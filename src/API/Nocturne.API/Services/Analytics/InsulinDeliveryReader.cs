using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>The insulin records of a read: the boluses of its window, and the records its basal is delivered from.</summary>
public readonly record struct InsulinRecords(List<Bolus> ManualBoluses, List<Bolus> AlgorithmBoluses, BasalRecords Basal)
{
    /// <inheritdoc cref="BasalRecords.TempBasals"/>
    public List<TempBasal> TempBasals => Basal.TempBasals;

    public PumpSuspensions Suspensions => Basal.Suspensions;

    /// <inheritdoc cref="BasalRecords.InjectionsGiven"/>
    public List<BasalInjection> BasalInjections => Basal.InjectionsGiven;
}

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
/// manual boluses behind <see cref="InsulinDeliveryStatistics.ManualBolus"/> as they are stored: a person can open
/// one of them and save it, so none is cut to what it has given (<see cref="InsulinDeliveryReader.GivenSoFar"/>).
/// </summary>
public sealed record InsulinDeliveryRead(InsulinDeliveryStatistics Statistics, List<Bolus> ManualBoluses);

/// <summary>
/// Reads the insulin records of a window and the basal delivered in it, and assembles
/// <see cref="InsulinDeliveryStatistics"/> from them.
/// </summary>
/// <remarks>
/// Every figure of basal over a window is <see cref="DeliverAsync"/> of the records <see cref="ReadRecordsAsync"/>,
/// <see cref="ReadBasalAsync"/> or <see cref="ReadBasalOfSourcesAsync"/> read, so they agree on what was delivered and
/// on whether it is all of it. What left the pump is <see cref="PumpDeliveredAsync"/>.
/// </remarks>
public sealed class InsulinDeliveryReader(
    IBolusRepository bolusRepository,
    ICarbIntakeRepository carbIntakeRepository,
    ITempBasalRepository tempBasalRepository,
    IBasalInjectionRepository basalInjectionRepository,
    IStateSpanRepository stateSpanRepository,
    IPumpSnapshotRepository pumpSnapshotRepository,
    IBasalSegmentService basalSegments,
    IStatisticsService statisticsService,
    ICategoryReadContext categoryReadContext,
    TimeProvider timeProvider)
{
    /// <remarks>
    /// Every collection is read uncapped. An AID pump writes a TempBasal and often an SMB every
    /// ~5 minutes, so any fixed limit truncates a multi-month window to its oldest records and
    /// understates every total computed from it.
    /// <paramref name="alongside"/> holds reads the caller started before calling, joined into the
    /// same <see cref="Task.WhenAll(Task[])"/> so a failure here still observes them.
    /// </remarks>
    public Task<InsulinRecords> ReadRecordsAsync(
        DateTime from, DateTime to, CancellationToken ct, params Task[] alongside) =>
        ReadRecordsCoreAsync(from, to, ReadManualBolusesAsync(from, to, ct), ct, alongside);

    /// <summary>The records of basal delivery over the window, every collection uncapped.</summary>
    public async Task<BasalRecords> ReadBasalAsync(DateTime from, DateTime to, CancellationToken ct) =>
        (await ReadBasalCoreAsync(from, to, ct)).Basal;

    /// <summary>
    /// As <see cref="ReadBasalAsync"/>, without the columns no total needs, for a window of a year, and only the temp
    /// basals, algorithm boluses and injections of <paramref name="dataSources"/> when given. A suspension carries no
    /// insulin, so those of every source are read.
    /// </summary>
    public async Task<BasalRecords> ReadBasalOfSourcesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<string>? dataSources, CancellationToken ct)
    {
        var readStart = BasalRecords.ReadStart(from);
        var temps = tempBasalRepository.GetDeliveriesAsync(readStart, to, dataSources, ct);
        var algorithmBoluses = bolusRepository.GetAlgorithmTimesAsync(readStart, to, dataSources, ct);
        var suspensions = ReadBasalSuspensionsAsync(from, to, ct);
        var injections = ReadBasalInjectionsAsync(from, to, ct);
        await Task.WhenAll(temps, algorithmBoluses, suspensions, injections);
        var (copies, scheduleRead) = await ReadExtendedBolusCopiesAsync(await temps, dataSources, to, ct);
        return new BasalRecords(
            from,
            to,
            copies.TempBasals,
            await algorithmBoluses,
            await suspensions,
            (await injections).Where(i => dataSources is null || (i.DataSource is { } source && dataSources.Contains(source))))
        {
            ScheduleRead = scheduleRead,
        };
    }

    /// <summary>
    /// The basal delivered over <c>[startUtc, endUtc]</c> up to now: the window <paramref name="records"/> were read over,
    /// or one inside it. <paramref name="schedule"/> counts for the time a pump reported nothing.
    /// </summary>
    public Task<DeliveredBasal> DeliverAsync(
        BasalRecords records, DateTime startUtc, DateTime endUtc, BasalScheduleAccess schedule, CancellationToken ct) =>
        records.Within(startUtc, endUtc).DeliverAsync(schedule, UntilMills(endUtc), ct);

    /// <summary>
    /// As <see cref="DeliverAsync"/>, for a total of the insulin of <c>[startUtc, endUtc]</c>, which
    /// <paramref name="records"/> hold. A window with no insulin and no carbs recorded has none: its schedule alone
    /// would read as insulin that was given. The rate of a dose given before it still reaches into it.
    /// </summary>
    /// <returns>The basal, and whether anything was recorded.</returns>
    public async Task<(DeliveredBasal Basal, bool Recorded)> DeliverTotalAsync(
        InsulinDeliveryRecords records, DateTime startUtc, DateTime endUtc, BasalScheduleAccess schedule, CancellationToken ct)
    {
        var within = records.Insulin.Basal.Within(startUtc, endUtc);
        var recorded = records.Insulin.ManualBoluses.Count > 0
            || records.Insulin.AlgorithmBoluses.Count > 0
            || records.Carbs.Count > 0
            || within.InjectionsGiven.Count > 0
            || StatisticsService.DeliveredWithin(within.TempBasals, within.Suspensions, startUtc, UntilMills(endUtc)).Any();
        var basal = await DeliverAsync(within, startUtc, endUtc, recorded ? schedule : BasalScheduleAccess.NotReadable, ct);
        return (basal, recorded);
    }

    /// <summary>
    /// Whether insulin or carbs were recorded in <c>[fromMills, toMills)</c>, a part of the window
    /// <paramref name="basal"/> was delivered over. A day without has no total of its own, for the reason given on
    /// <see cref="DeliverTotalAsync"/>; its schedule still counts to the total of a longer window that has records.
    /// </summary>
    public static bool RecordedWithin(InsulinDeliveryRecords records, DeliveredBasal basal, long fromMills, long toMills) =>
        basal.RecordedWithin(fromMills, toMills)
        || records.Insulin.ManualBoluses.Any(b => b.Mills >= fromMills && b.Mills < toMills)
        || records.Carbs.Any(c => c.Mills >= fromMills && c.Mills < toMills);

    /// <summary>
    /// Says on <paramref name="statistics"/> what its basal leaves out. A split without the time left to a withheld
    /// schedule would differ from the owner's, so it has no percentages.
    /// </summary>
    public static void Annotate(InsulinDeliveryStatistics statistics, DeliveredBasal basal)
    {
        statistics.IsBasalEstimated = basal.IsEstimated;
        statistics.BasalScheduleMissingHours = basal.ScheduleMissingHours;
        statistics.BasalScheduleWithheldHours = basal.ScheduleWithheldHours;
        if (basal.ScheduleWithheldHours > 0)
            statistics.BasalPercent = statistics.BolusPercent = null;
    }

    /// <summary>
    /// Whether the person was on a pump in the window or shortly before it (<see cref="BasalRecords.ReadStart"/>): a
    /// record of what one delivered, a suspension, or a status it sent. A status is device data, which the basal
    /// figures do not ask for, so <see cref="DeliveredBasal.ScheduleMissingHours"/> goes by the records alone.
    /// </summary>
    public async Task<bool> ShowsAPumpAsync(DateTime from, DateTime to, CancellationToken ct) =>
        (await pumpSnapshotRepository.GetLatestFromPumpAsync(to, ct) is { } status
            && ChartDataService.PumpContactMills(status) >= BasalRecords.ReadStart(from).ToMills())
        || (await ReadBasalAsync(from, to, ct)).HoldsAPumpRecord;

    /// <summary>
    /// The basal that left the pump between two instants, for the insulin its reservoir still holds. An injection does
    /// not come from the reservoir and does not stop the pump, so none is read and the schedule runs beside one.
    /// </summary>
    /// <param name="from">Start of the window.</param>
    /// <param name="to">End of the window, which may be in the past.</param>
    /// <param name="tempBasalLimit">The most temp basals to read, oldest first.</param>
    /// <param name="ct">Cancels the reads.</param>
    public async Task<PumpDelivered> PumpDeliveredAsync(
        DateTime from, DateTime to, int tempBasalLimit, CancellationToken ct)
    {
        var readStart = StatisticsService.TempBasalReadStart(from);
        var stored = (await tempBasalRepository.GetAsync(readStart, to, null, null, tempBasalLimit, 0, false, ct)).ToList();
        var (copies, _) = await ReadExtendedBolusCopiesAsync(stored, null, to, ct, givenAfter: from);
        var records = new BasalRecords(
            from,
            to,
            copies.TempBasals,
            await bolusRepository.GetAlgorithmTimesAsync(readStart, to, null, ct),
            await ReadPumpSuspensionsAsync(from, to, ct),
            []);
        var delivered = await records.DeliverAsync(ScheduleOver(from, to), to.ToMills(), ct);
        return new PumpDelivered(
            delivered.Pieces.Sum(p => StatisticsService.GetTempBasalInsulin(p) ?? 0), delivered.UncountedTime, stored.Count, copies);
    }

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
    public Task<List<TempBasal>> ReadTempBasalsAsync(DateTime from, DateTime to, CancellationToken ct) =>
        ReadTempBasalsAsync(tempBasalRepository, bolusRepository, basalSegments, stateSpanRepository, from, to, ct);

    /// <summary>
    /// The records <see cref="ReadTempBasalsAsync(DateTime, DateTime, CancellationToken)"/> reads, as they are stored, for
    /// a caller that writes one back.
    /// </summary>
    public async Task<List<TempBasal>> ReadStoredTempBasalsAsync(DateTime from, DateTime to, CancellationToken ct) =>
        [.. await StoredTempBasalsAsync(tempBasalRepository, from, to, ct)];

    private async Task<(ExtendedBolusCopies Copies, bool ScheduleRead)> ReadExtendedBolusCopiesAsync(
        IEnumerable<TempBasal> temps, IReadOnlyCollection<string>? dataSources, DateTime to, CancellationToken ct,
        DateTime? givenAfter = null)
    {
        List<TempBasal> read = [.. temps];
        var scheduleRead = await FillExtendedBolusRatesAsync(read, ct);
        return (await ExtendedBolusCopies.ReadAsync(
            read, bolusRepository, basalSegments, stateSpanRepository, dataSources, to, ct, givenAfter), scheduleRead);
    }

    /// <summary>
    /// Fills the scheduled rate of each extended bolus delivered as a temp basal that reports none, so every figure of
    /// these records divides it into the same basal and bolus (<see cref="DeliveredPieceSplit"/>).
    /// </summary>
    /// <remarks>
    /// Done whether or not the caller may read therapy settings, since no reader of these records serves the rate. The
    /// time a pump reported nothing still goes by the caller's <see cref="BasalScheduleAccess"/>. A schedule that cannot
    /// be read fails the report: figures divided without it would look right.
    /// </remarks>
    /// <returns>Whether the schedule was read.</returns>
    private async Task<bool> FillExtendedBolusRatesAsync(List<TempBasal> temps, CancellationToken ct)
    {
        var unfilled = temps.Where(t => t.Origin == TempBasalOrigin.ExtendedBolus && MissesScheduledRate(t)).ToList();
        if (unfilled.Count == 0 || categoryReadContext.IsShare)
            return false;

        var (first, last) = (unfilled.Min(t => t.StartTimestamp), unfilled.Max(t => t.StartTimestamp));
        await FillMissingScheduledRatesAsync(
            unfilled, BasalScheduleAccess.From(async token => await ReadBasalScheduleAsync(first, last.AddMilliseconds(1), token)), ct);
        return true;
    }

    /// <summary>
    /// The temp basal that started last at or before <paramref name="to"/>, however long ago; null when there is none. An
    /// extended bolus given beside the basal (<see cref="TempBasal.ExtendedBolusRate"/>) sets no basal rate, so it is none.
    /// </summary>
    public async Task<TempBasal?> ReadNewestTempBasalAsync(DateTime to, CancellationToken ct)
    {
        const int page = 20;
        for (var offset = 0; ; offset += page)
        {
            var read = (await tempBasalRepository.GetAsync(null, to, null, null, limit: page, offset: offset, descending: true, ct: ct)).ToList();
            if (read.Find(t => t.ExtendedBolusRate is null) is { } newest)
                return newest;
            if (read.Count < page)
                return null;
        }
    }

    /// <inheritdoc cref="IStateSpanRepository.GetNewestPumpSuspensionAsync"/>
    public Task<StateSpan?> ReadNewestPumpSuspensionAsync(DateTime to, CancellationToken ct) =>
        stateSpanRepository.GetNewestPumpSuspensionAsync(to, ct);

    /// <inheritdoc cref="StatisticsService.ReadPumpSuspensionsAsync"/>
    public Task<PumpSuspensions> ReadPumpSuspensionsAsync(DateTime windowStart, DateTime to, CancellationToken ct) =>
        StatisticsService.ReadPumpSuspensionsAsync(
            stateSpanRepository, tempBasalRepository, bolusRepository, pumpSnapshotRepository, windowStart, to, ct);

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
    public static async Task<List<TempBasal>> ReadTempBasalsAsync(
        ITempBasalRepository repository,
        IBolusRepository boluses,
        IBasalSegmentService basalSegments,
        IStateSpanRepository stateSpans,
        DateTime from,
        DateTime to,
        CancellationToken ct) =>
        (await ExtendedBolusCopies.ReadAsync(
            await StoredTempBasalsAsync(repository, from, to, ct), boluses, basalSegments, stateSpans, null, to, ct)).TempBasals;

    private static Task<IEnumerable<TempBasal>> StoredTempBasalsAsync(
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
    /// The profile's basal schedule for the window, read from <see cref="StatisticsService.TempBasalReadStart"/> so that
    /// it also gives the scheduled rate of a temp basal that began before the window.
    /// </summary>
    /// <param name="startUtc">Start of the window.</param>
    /// <param name="endUtc">End of the window.</param>
    /// <param name="readable">As for <see cref="ScheduleFrom"/>.</param>
    public BasalScheduleAccess ScheduleOver(DateTime startUtc, DateTime endUtc, bool readable = true) =>
        ScheduleFrom(
            async ct => await ReadBasalScheduleAsync(StatisticsService.TempBasalReadStart(startUtc), endUtc, ct), readable);

    /// <summary>
    /// The schedule <paramref name="read"/> gives. No schedule is shared, so a public share would read an empty one, which
    /// is not a missing one.
    /// </summary>
    /// <param name="read">Reads the schedule.</param>
    /// <param name="readable">False for a caller that may not read therapy settings.</param>
    public BasalScheduleAccess ScheduleFrom(Func<CancellationToken, Task<ProfileBasalSchedule?>> read, bool readable = true) =>
        categoryReadContext.IsShare ? BasalScheduleAccess.Withheld
        : readable ? BasalScheduleAccess.From(read)
        : BasalScheduleAccess.NotReadable;

    /// <summary>
    /// <paramref name="boluses"/> with what each has given by now (<see cref="BolusDelivery.GivenBy"/>), which is what
    /// a total counts of an extended bolus that still runs, as it does of a temp basal.
    /// </summary>
    public List<Bolus> GivenSoFar(IEnumerable<Bolus> boluses)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        return [.. boluses.Select(b => BolusDelivery.GivenBy(b, now))];
    }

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
    /// <paramref name="schedule"/> is <see cref="ScheduleOver"/> the window, which starts where the temps do.
    /// </summary>
    public static async Task FillMissingScheduledRatesAsync(
        IEnumerable<TempBasal> tempBasals, BasalScheduleAccess schedule, CancellationToken ct)
    {
        var unfilled = tempBasals.Where(MissesScheduledRate).ToList();
        if (unfilled.Count == 0 || await schedule.ReadAsync(ct) is not { } profile)
            return;

        var scheduled = new ScheduledBasal(profile.Segments, profile.Overrides);
        foreach (var tb in unfilled)
        {
            tb.ScheduledRate = scheduled.At(tb.StartMills);
            if (tb.ExtendedBolusRate is { } extended)
                tb.Rate = (tb.ScheduledRate ?? 0) + extended;
        }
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
    /// The profile's basal schedule gives the split of <see cref="InsulinDeliveryStatistics.TotalBasal"/> into scheduled
    /// and additional basal, and counts for the time a pump reported nothing. A caller that serves neither part, and may
    /// not read therapy settings, computes over
    /// <see cref="ReadDeliveryRecordsAsync(DateTime, DateTime, CancellationToken)"/> with
    /// <see cref="BasalScheduleAccess.NotReadable"/>.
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
        var schedule = ScheduleOver(startDt, endDt);
        await FillMissingScheduledRatesAsync(records.Insulin.TempBasals, schedule, ct);
        var (basal, recorded) = await DeliverTotalAsync(records, startDt, endDt, schedule, ct);

        var statistics = Calculate(records, basal, startDate, endDate);
        statistics.NothingRecorded = !recorded;
        return new InsulinDeliveryRead(statistics, [.. await treatments.ManualBoluses]);
    }

    /// <summary>
    /// The records <see cref="ReadAsync"/> computes its figures from, read as it reads them, every collection uncapped.
    /// </summary>
    public Task<InsulinDeliveryRecords> ReadDeliveryRecordsAsync(DateTime startUtc, DateTime endUtc, CancellationToken ct) =>
        ReadDeliveryRecordsAsync(startUtc, endUtc, TreatmentRangeReads.Start(bolusRepository, carbIntakeRepository, startUtc, endUtc, ct), ct);

    /// <summary>
    /// <see cref="IStatisticsService.CalculateInsulinDeliveryStatistics"/> over the boluses and carbs of
    /// <paramref name="records"/> and the <paramref name="basal"/> delivered over the same window, a temp basal still
    /// running counted up to now.
    /// </summary>
    public InsulinDeliveryStatistics Calculate(
        InsulinDeliveryRecords records, DeliveredBasal basal, DateTime startDate, DateTime endDate)
    {
        var statistics = statisticsService.CalculateInsulinDeliveryStatistics(
            records.Insulin.ManualBoluses,
            records.Insulin.AlgorithmBoluses,
            basal.TempBasals,
            basal.Suspensions,
            records.Carbs,
            startDate,
            endDate,
            UntilMills(DateTime.SpecifyKind(endDate, DateTimeKind.Utc)),
            basal.InjectionsGiven);
        Annotate(statistics, basal);
        return statistics;
    }

    private async Task<InsulinDeliveryRecords> ReadDeliveryRecordsAsync(
        DateTime startUtc, DateTime endUtc, TreatmentRangeReads treatments, CancellationToken ct)
    {
        var insulin = await ReadRecordsCoreAsync(startUtc, endUtc, treatments.ManualBoluses, ct, treatments.Carbs);
        return new InsulinDeliveryRecords(insulin, (await treatments.Carbs).ToList());
    }

    private Task<IEnumerable<Bolus>> ReadManualBolusesAsync(DateTime from, DateTime to, CancellationToken ct) =>
        bolusRepository.GetAsync(from, to, null, null, int.MaxValue, descending: false, kind: BolusKind.Manual, ct: ct);

    private async Task<InsulinRecords> ReadRecordsCoreAsync(
        DateTime from,
        DateTime to,
        Task<IEnumerable<Bolus>> manualTask,
        CancellationToken ct,
        params Task[] alongside)
    {
        var basalTask = ReadBasalCoreAsync(from, to, ct);
        await Task.WhenAll([manualTask, basalTask, .. alongside]);

        var (basal, algorithmBoluses, copies) = await basalTask;
        return new InsulinRecords(
            GivenSoFar(copies.Split(await manualTask)),
            GivenSoFar(algorithmBoluses.Where(b => b.Timestamp >= from)),
            basal);
    }

    /// <summary>
    /// <see cref="ReadBasalAsync"/>, with the algorithm boluses it read, which begin at
    /// <see cref="BasalRecords.ReadStart"/> and not at the window.
    /// </summary>
    private async Task<(BasalRecords Basal, List<Bolus> AlgorithmBoluses, ExtendedBolusCopies Copies)> ReadBasalCoreAsync(
        DateTime from, DateTime to, CancellationToken ct)
    {
        var readStart = BasalRecords.ReadStart(from);
        var algorithmTask = bolusRepository.GetAsync(
            readStart, to, null, null, int.MaxValue, descending: false, kind: BolusKind.Algorithm, ct: ct);
        var tempBasalTask = tempBasalRepository.GetAsync(
            readStart, to, null, null, int.MaxValue, descending: false, ct: ct);
        var suspensionTask = ReadBasalSuspensionsAsync(from, to, ct);
        var injectionTask = ReadBasalInjectionsAsync(from, to, ct);
        await Task.WhenAll(algorithmTask, tempBasalTask, suspensionTask, injectionTask);

        var algorithmBoluses = (await algorithmTask).ToList();
        var (copies, scheduleRead) = await ReadExtendedBolusCopiesAsync(await tempBasalTask, null, to, ct);
        var basal = new BasalRecords(
            from, to, copies.TempBasals, algorithmBoluses.Select(b => b.Timestamp), await suspensionTask, await injectionTask)
        {
            ScheduleRead = scheduleRead,
        };
        return (basal, algorithmBoluses, copies);
    }

    /// <summary>
    /// The suspensions from <see cref="BasalRecords.ReadStart"/>: <see cref="ReadPumpSuspensionsAsync"/> itself reads
    /// from <see cref="TempBasal.MaxDuration"/> before the window it is given.
    /// </summary>
    private Task<PumpSuspensions> ReadBasalSuspensionsAsync(DateTime from, DateTime to, CancellationToken ct) =>
        ReadPumpSuspensionsAsync(BasalRecords.ReadStart(from) + TempBasal.MaxDuration, to, ct);
}
