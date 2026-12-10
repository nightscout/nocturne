using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports.Datasets;

/// <summary>
/// What one report run has read, so a query is read once however many panels, layers and derived
/// sources name it: a dataset query by its key (<see cref="ReportSpecValidator.ReadKey"/>), and below that the
/// readings and their analysis (<see cref="RangeAnalyticsReader.Analyse"/>) and the dashboard chart payload by range,
/// which several datasets share. The audit counts each read once. One per run (<see cref="ReportRunContext.Cache"/>);
/// the layers run in turn, so it is not locked.
/// </summary>
/// <remarks>
/// <para>
/// The readings, and the insulin and carb records, of a range inside one already read are taken from that read
/// (<see cref="GlucoseAsync"/>, <see cref="InsulinAsync"/>); the target range schedule in force is read once
/// (<see cref="ScheduleAsync"/>); the other reads are shared only by an exact key or range.
/// </para>
/// <para>
/// No key names the reader, so a cache serves one: the first request binds it to its
/// <see cref="ReportDatasetRequest.Services"/>, whose database context carries the reader's tenant, share
/// categories and history clamp, and a request with other services is refused.
/// </para>
/// </remarks>
internal sealed class ReportRunCache
{
    /// <summary>The interval the chart payload's IOB, COB and basal series are computed at.</summary>
    private const int ChartIntervalMinutes = 5;

    private readonly Dictionary<string, Task<ReportDatasetOutput>> _reads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<EventResponseDataset.EventRun>> _events = new(StringComparer.Ordinal);
    /// <summary>
    /// The longest span one database read of the readings covers. A longer range, such as the span of a
    /// <c>rolling_figures</c> series, is read in spans of it.
    /// </summary>
    internal static readonly TimeSpan MaxGlucoseReadSpan = TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    /// <summary>
    /// The most glucose points one run holds, counted over every read it keeps: the raw readings (<see cref="GlucoseAsync"/>)
    /// and the glucose points of every chart payload (<see cref="ChartAsync"/>), against one budget. It is
    /// sized for the longest read a run makes, a <c>rolling_figures</c> range of
    /// <see cref="RollingFiguresParameters.MaxRangeDays"/> days and a window of <see cref="RollingFiguresParameters.MaxWindowDays"/>
    /// (273 days), from a sensor that reads each minute, with one more day of readings for the read's inclusive ends and
    /// a sensor that reads a little more often. A read that would hold more is refused (<see cref="ReportReadTooLargeException"/>).
    /// </summary>
    /// <remarks>
    /// The chart payload's IOB, COB and basal series and markers, the dataset outputs and the insulin and carb records are
    /// held outside it. A pump records insulin and carbs at most each few minutes, and counting them would refuse the read
    /// the limit is sized for, for a reader of treatments.
    /// </remarks>
    internal const int MaxHeldReadings = (RollingFiguresParameters.MaxRangeDays + RollingFiguresParameters.MaxWindowDays + 1) * 24 * 60;

    private readonly int _maxHeldReadings;
    private readonly List<GlucoseRead> _glucose = [];
    private readonly List<InsulinRead> _insulin = [];
    private readonly List<BasalScheduleRead> _basalSchedules = [];
    private readonly Dictionary<(long From, long To), InsulinDeliveryStatistics?> _insulinFigures = [];
    private Task<TargetRangeSchedule?>? _schedule;
    private readonly Dictionary<((long From, long To) Range, DiabetesPopulation Population), ExtendedGlucoseAnalytics> _analysis = [];
    private readonly Dictionary<(long From, long To), DashboardChartData> _chart = [];
    private readonly HashSet<(long From, long To)> _chartRefused = [];
    private Task<DiabetesPopulation>? _population;
    private TenantClock? _clock;
    private IServiceProvider? _reader;

    public ReportRunCache()
        : this(MaxHeldReadings)
    {
    }

    /// <param name="maxHeldReadings">The most readings the cache holds, less than <see cref="MaxHeldReadings"/> only in a test.</param>
    internal ReportRunCache(int maxHeldReadings) => _maxHeldReadings = maxHeldReadings;

    /// <summary>The dataset reads made so far, reads that share their costly part (<see cref="IReportDataset.SharedRead"/>) once.</summary>
    public int Reads => _counted.Count;

    /// <summary>Whether the read <paramref name="key"/> names has been made, so a run past its deadline still draws what it read.</summary>
    public bool Has(string key) => _reads.TryGetValue(key, out var task) && task.IsCompletedSuccessfully;

    /// <summary>
    /// The output of the read <paramref name="key"/> names, read the first time it is asked for. A read
    /// that failed or ran out of time stays so for every layer that names it; it is not read again.
    /// </summary>
    /// <param name="countKey">The key the read counts under (<see cref="ReportSpecValidator.CountKey"/>).</param>
    /// <param name="key">The key the read is held under, which every layer naming the same query shares.</param>
    /// <param name="read">Reads the output; run only when no earlier call named <paramref name="key"/>.</param>
    public Task<ReportDatasetOutput> ReadAsync(string key, string countKey, Func<Task<ReportDatasetOutput>> read)
    {
        _counted.Add(countKey);
        if (!_reads.TryGetValue(key, out var task))
        {
            task = read();
            _reads[key] = task;
        }
        return task;
    }

    /// <summary>
    /// The event groups' analysis for <paramref name="key"/>, computed and audited the first time only: every
    /// event dataset over the same groups and range reads it (<see cref="EventResponseDataset.ComputeAsync"/>).
    /// </summary>
    public Task<EventResponseDataset.EventRun> EventsAsync(string key, Func<Task<EventResponseDataset.EventRun>> compute)
    {
        if (!_events.TryGetValue(key, out var task))
        {
            task = compute();
            _events[key] = task;
        }
        return task;
    }

    /// <summary>
    /// The canonical readings over the request's range, bounds inclusive as the repository reads them. A range inside
    /// one this reader has read is taken from that read; any other is read, and recorded for the audit, once.
    /// </summary>
    /// <remarks>
    /// The read is the request's own range, never wider, in pieces of at most <see cref="MaxGlucoseReadSpan"/> and
    /// <see cref="ReportDatasetRequest.MaxWholeRows"/> rows. Every row filter the repository applies is decided by the
    /// row and the exclusion spans over its time, never by the range read, so the rows of a range inside a read are the
    /// rows a read of that range returns.
    /// </remarks>
    /// <exception cref="ReportReadTooLargeException">The read, with the reads it does not replace and the chart payloads
    /// held, holds more than <see cref="MaxHeldReadings"/> glucose points.</exception>
    public async Task<IReadOnlyList<SensorGlucose>> GlucoseAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var services = ReaderOf(request);
        var from = AtDatabasePrecision(request.From.UtcDateTime);
        var to = AtDatabasePrecision(request.To.UtcDateTime);
        if (_glucose.Find(r => r.From <= from && to <= r.To) is { } held)
            return held.Slice(from, to);

        var kept = _glucose.Where(r => !(from <= r.From && r.To <= to)).Sum(r => r.Rows.Length) + ChartGlucosePoints;
        var rows = await ReadGlucoseAsync(
            services.GetRequiredService<ISensorGlucoseRepository>(), from, to, _maxHeldReadings - kept, cancellationToken);
        if (rows.Length > 0)
            request.ReadLog.Record(ReportReadCategory.Glucose, rows.Length);
        _glucose.RemoveAll(r => from <= r.From && r.To <= to);
        _glucose.Add(new GlucoseRead(from, to, rows));
        return rows;
    }

    /// <summary>The services of the reader this cache serves, bound by its first request.</summary>
    /// <exception cref="InvalidOperationException">The request reads as another reader.</exception>
    private IServiceProvider ReaderOf(ReportDatasetRequest request)
    {
        _reader ??= request.Services;
        return ReferenceEquals(_reader, request.Services)
            ? _reader
            : throw new InvalidOperationException("A report run cache serves one reader; this request reads as another.");
    }

    /// <summary>
    /// The canonical readings over [<paramref name="from"/>, <paramref name="to"/>] in observation order, read a span
    /// and a page at a time. Each page resumes after the last row read, so a row at a span's end is read once, and its
    /// window starts at that row's time, which the index seeks to. Refused once it passes <paramref name="most"/> rows.
    /// </summary>
    private static async Task<SensorGlucose[]> ReadGlucoseAsync(
        ISensorGlucoseRepository repository, DateTime from, DateTime to, int most, CancellationToken cancellationToken)
    {
        var rows = new List<SensorGlucose>();
        var start = from;
        while (true)
        {
            var end = to - start > MaxGlucoseReadSpan ? start + MaxGlucoseReadSpan : to;
            while (true)
            {
                var last = rows.Count > 0 ? rows[^1] : null;
                var page = (await repository.GetForAnalyticsAsync(
                    last is not null && last.Timestamp > start ? last.Timestamp : start, end, null, null, ReportDatasetRequest.MaxWholeRows, descending: false,
                    afterTimestamp: last?.Timestamp, afterId: last?.Id, ct: cancellationToken,
                    streams: GlucoseStreams.Canonical)).ToList();
                rows.AddRange(page);
                if (rows.Count > most)
                    throw new ReportReadTooLargeException();
                if (page.Count < ReportDatasetRequest.MaxWholeRows)
                    break;
            }
            if (end >= to)
                return [.. rows];
            start = end;
        }
    }

    /// <summary>
    /// <paramref name="at"/> as the database compares it: a timestamp is stored to the microsecond, and a bound is
    /// sent truncated to it.
    /// </summary>
    private static DateTime AtDatabasePrecision(DateTime at) =>
        new(at.Ticks - at.Ticks % TimeSpan.TicksPerMicrosecond, at.Kind);

    /// <summary>One read of the readings: its inclusive bounds and its rows in observation order.</summary>
    private sealed record GlucoseRead(DateTime From, DateTime To, SensorGlucose[] Rows)
    {
        /// <summary>The rows from <paramref name="from"/> to <paramref name="to"/>, both inclusive, without a copy.</summary>
        public IReadOnlyList<SensorGlucose> Slice(DateTime from, DateTime to)
        {
            var start = FirstAtOrAfter(from, inclusive: true);
            var end = FirstAtOrAfter(to, inclusive: false);
            return start == 0 && end == Rows.Length ? Rows : new ArraySegment<SensorGlucose>(Rows, start, Math.Max(0, end - start));
        }

        /// <summary>The index of the first row at or after <paramref name="at"/>, or strictly after it when not <paramref name="inclusive"/>.</summary>
        private int FirstAtOrAfter(DateTime at, bool inclusive)
        {
            int low = 0, high = Rows.Length;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (inclusive ? Rows[middle].Timestamp < at : Rows[middle].Timestamp <= at)
                    low = middle + 1;
                else
                    high = middle;
            }
            return low;
        }
    }

    /// <summary>
    /// The insulin and carb records over the request's range as <see cref="InsulinDeliveryReader.ReadDeliveryRecordsAsync(DateTime, DateTime, CancellationToken)"/>
    /// reads them. A range inside one already read is taken from that read; any other is read, and recorded for the
    /// audit, once.
    /// </summary>
    /// <remarks>
    /// Each repository bounds its read by the record's own time, both ends inclusive, and temp basals from
    /// <see cref="StatisticsService.TempBasalReadStart"/>, which is earlier for an earlier start, so a read holds the
    /// records of every range inside it.
    /// </remarks>
    public async Task<InsulinDeliveryRecords> InsulinAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var from = AtDatabasePrecision(request.From.UtcDateTime);
        var to = AtDatabasePrecision(request.To.UtcDateTime);
        var services = ReaderOf(request);
        if (_insulin.Find(r => r.From <= from && to <= r.To) is { } held)
            return held.Slice(from, to);

        var records = await services.GetRequiredService<InsulinDeliveryReader>().ReadDeliveryRecordsAsync(from, to, cancellationToken);
        if (records.Count > 0)
            request.ReadLog.Record(ReportReadCategory.Treatments, records.Count);
        _insulin.RemoveAll(r => from <= r.From && r.To <= to);
        _insulin.Add(new InsulinRead(from, to, records));
        return records;
    }

    /// <summary>
    /// The insulin delivery figures over the request's range, as <c>GET /api/v4/statistics/insulin-delivery-stats</c>
    /// computes them from the records of <see cref="InsulinAsync"/>, or null when no insulin or carb record is in it.
    /// With <see cref="Scope.TherapyRead"/> the profile's basal schedule counts for the time no delivery covers
    /// (<see cref="InsulinDeliveryReader.ScheduledBasalFillUnlessInjectedAsync"/>); without it the schedule is not read and
    /// the basal is the recorded delivery, which <see cref="InsulinDeliveryStatistics.IsBasalEstimated"/> says. Computed
    /// once per range.
    /// </summary>
    public async Task<InsulinDeliveryStatistics?> InsulinFiguresAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        ReaderOf(request);
        var key = Key(request);
        if (_insulinFigures.TryGetValue(key, out var cached))
            return cached;

        var records = await InsulinAsync(request, cancellationToken);
        InsulinDeliveryStatistics? figures = null;
        if (records.Count > 0)
        {
            var reader = request.Services.GetRequiredService<InsulinDeliveryReader>();
            ScheduledBasalFill? fill = null;
            if (request.HasScope(Scope.TherapyRead)
                && !reader.InjectionsReachWindow(records.Insulin.BasalInjections, request.From.UtcDateTime, request.To.UtcDateTime))
            {
                var schedule = await BasalScheduleAsync(request, cancellationToken);
                var insulin = records.Insulin;
                fill = await reader.ScheduledBasalFillUnlessInjectedAsync(
                    insulin.TempBasals, insulin.AlgorithmBoluses, insulin.Suspensions, request.From.UtcDateTime, request.To.UtcDateTime,
                    insulin.BasalInjections, cancellationToken, schedule.Segments, schedule.Overrides);
            }
            figures = reader.Calculate(records, request.From.UtcDateTime, request.To.UtcDateTime, fill);
        }
        _insulinFigures[key] = figures;
        return figures;
    }

    /// <summary>
    /// The profile's basal schedule and override scale factors over the request's range. A range inside one already
    /// read is taken from that read, which the fill cuts to the range; any other is read, and recorded for the audit as a
    /// read of the profile, once.
    /// </summary>
    public async Task<ProfileBasalSchedule> BasalScheduleAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var services = ReaderOf(request);
        var from = AtDatabasePrecision(request.From.UtcDateTime);
        var to = AtDatabasePrecision(request.To.UtcDateTime);
        if (_basalSchedules.Find(r => r.From <= from && to <= r.To) is { } held)
            return held.Schedule;

        var schedule = await services.GetRequiredService<InsulinDeliveryReader>().ReadBasalScheduleAsync(from, to, cancellationToken);
        request.ReadLog.Record(ReportReadCategory.Profiles, 0);
        _basalSchedules.RemoveAll(r => from <= r.From && r.To <= to);
        _basalSchedules.Add(new BasalScheduleRead(from, to, schedule));
        return schedule;
    }

    /// <summary>One read of the basal schedule: its bounds and what it read.</summary>
    private sealed record BasalScheduleRead(DateTime From, DateTime To, ProfileBasalSchedule Schedule);

    /// <summary>One read of the insulin and carb records: its inclusive bounds and its records.</summary>
    private sealed record InsulinRead(DateTime From, DateTime To, InsulinDeliveryRecords Records)
    {
        public InsulinDeliveryRecords Slice(DateTime from, DateTime to)
        {
            List<T> Within<T>(IReadOnlyList<T> records, Func<T, DateTime> at, DateTime start) =>
                [.. records.Where(r => at(r) >= start && at(r) <= to)];
            var insulin = Records.Insulin;
            return new InsulinDeliveryRecords(
                new InsulinRecords(
                    Within(insulin.ManualBoluses, b => b.Timestamp, from),
                    Within(insulin.AlgorithmBoluses, b => b.Timestamp, from),
                    Within(insulin.TempBasals, t => t.StartTimestamp, StatisticsService.TempBasalReadStart(from)),
                    insulin.Suspensions,
                    Within(insulin.BasalInjections, i => i.Timestamp, from)),
                Within(Records.Carbs, c => c.Timestamp, from));
        }
    }

    /// <summary>
    /// The target range schedule in force, read by <paramref name="read"/> once: the schedule active now, which no range
    /// changes.
    /// </summary>
    public Task<TargetRangeSchedule?> ScheduleAsync(ReportDatasetRequest request, Func<Task<TargetRangeSchedule?>> read)
    {
        ReaderOf(request);
        return _schedule ??= read();
    }

    /// <summary>
    /// The readings' analysis as <c>GET /api/v4/statistics/range-analytics</c> computes it
    /// (<see cref="RangeAnalyticsReader.Analyse"/>), once per range and population. No treatment is read for it, so it
    /// has no <see cref="ExtendedGlucoseAnalytics.TreatmentSummary"/>, whatever the caller's scopes. It measures against
    /// the person's target group (<see cref="PopulationAsync"/>), or the standard's fixed ranges for a read that asks for
    /// them (<see cref="GlucoseAnalysisParameters.StandardRanges"/>).
    /// </summary>
    public async Task<ExtendedGlucoseAnalytics> AnalysisAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        ReaderOf(request);
        var population = request.Parameters is GlucoseAnalysisParameters { StandardRanges: true }
            ? TargetGroups.Default
            : await PopulationAsync(request, cancellationToken);
        var key = (Key(request), population);
        if (_analysis.TryGetValue(key, out var cached))
            return cached;

        var entries = await GlucoseAsync(request, cancellationToken);
        var clock = await ClockAsync(request, cancellationToken);
        var analysis = request.Services.GetRequiredService<RangeAnalyticsReader>().Analyse(
            entries, request.From.UtcDateTime, request.To.UtcDateTime, population, clock);
        _analysis[key] = analysis;
        return analysis;
    }

    /// <summary>
    /// The population whose target range a run's analysis measures time in range against: the person's target
    /// group (<see cref="IPatientRecordRepository.GetTargetPopulationAsync"/>), read once per run and recorded for the
    /// audit in each log that uses it.
    /// </summary>
    public async Task<DiabetesPopulation> PopulationAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var population = await (_population ??= ReaderOf(request).GetRequiredService<IPatientRecordRepository>().GetTargetPopulationAsync(cancellationToken));
        request.ReadLog.Record(ReportReadCategory.TargetGroup, 0);
        return population;
    }

    /// <summary>The tenant's clock, resolved once per run.</summary>
    public async Task<TenantClock> ClockAsync(ReportDatasetRequest request, CancellationToken cancellationToken) =>
        _clock ??= await ReaderOf(request).GetRequiredService<TenantClockResolver>().ResolveAsync(cancellationToken);

    /// <summary>
    /// The dashboard chart's payload over the request's range, without the health series, redacted
    /// for the caller as its endpoint redacts (<see cref="ChartDataReadScopeGuard"/>). Nothing is
    /// recorded here: each dataset records what it serves of it.
    /// </summary>
    /// <exception cref="ReportReadTooLargeException">The payload's glucose points, with the readings and chart payloads
    /// held, are more than <see cref="MaxHeldReadings"/>; the payload is not kept, and asking for the range again is refused
    /// without reading it.</exception>
    public async Task<DashboardChartData> ChartAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        ReaderOf(request);
        var key = Key(request);
        if (_chart.TryGetValue(key, out var cached))
            return cached;
        if (_chartRefused.Contains(key))
            throw new ReportReadTooLargeException();

        var data = await request.Services.GetRequiredService<IChartDataService>().GetDashboardChartDataAsync(
            request.From.ToUnixTimeMilliseconds(), request.To.ToUnixTimeMilliseconds(), ChartIntervalMinutes,
            includeHealthSeries: false, cancellationToken);
        data = ChartDataReadScopeGuard.Redact(data, request.GrantedScopes);
        data.TrackerMarkers = [];
        if (_glucose.Sum(r => r.Rows.Length) + ChartGlucosePoints + data.GlucoseData.Count > _maxHeldReadings)
        {
            _chartRefused.Add(key);
            throw new ReportReadTooLargeException();
        }
        _chart[key] = data;
        return data;
    }

    private int ChartGlucosePoints => _chart.Values.Sum(c => c.GlucoseData.Count);

    private static (long, long) Key(ReportDatasetRequest request) =>
        (request.From.ToUnixTimeMilliseconds(), request.To.ToUnixTimeMilliseconds());
}
