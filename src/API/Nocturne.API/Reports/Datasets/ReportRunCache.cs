using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports.Datasets;

/// <summary>
/// What one report run has read, so a query is read once however many panels, layers and derived
/// sources name it: a dataset query by its key (<see cref="ReportReadKey"/>), and below that the
/// readings and the dashboard chart payload by range, which several datasets share. The audit counts
/// each read once. One per run (<see cref="ReportRunContext.Cache"/>); the layers run in turn, so it
/// is not locked.
/// </summary>
/// <remarks>
/// The readings of a range inside one already read are taken from that read (<see cref="GlucoseAsync"/>); the
/// other reads are shared only by an exact key or range.
/// </remarks>
internal sealed class ReportRunCache
{
    /// <summary>The population whose target range a run's analysis measures time in range against.</summary>
    internal const DiabetesPopulation Population = DiabetesPopulation.Type1Adult;

    /// <summary>The interval the chart payload's IOB, COB and basal series are computed at.</summary>
    private const int ChartIntervalMinutes = 5;

    private readonly Dictionary<string, Task<ReportDatasetOutput>> _reads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<EventResponseDataset.EventRun>> _events = new(StringComparer.Ordinal);
    /// <summary>
    /// The longest span one database read of the readings covers: the <see cref="IReportDataset.MaxRange"/> of every
    /// dataset that reads them here. A longer range is read in spans of it.
    /// </summary>
    internal static readonly TimeSpan MaxGlucoseReadSpan = TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    private readonly List<GlucoseRead> _glucose = [];
    private readonly Dictionary<(long From, long To), ExtendedGlucoseAnalytics> _analysis = [];
    private readonly Dictionary<(long From, long To), DashboardChartData> _chart = [];
    private TenantClock? _clock;

    /// <summary>The dataset reads made so far, reads that share their costly part (<see cref="IReportDataset.SharedRead"/>) once.</summary>
    public int Reads => _counted.Count;

    /// <summary>Whether the read <paramref name="key"/> names has been made, so a run past its deadline still draws what it read.</summary>
    public bool Has(string key) => _reads.TryGetValue(key, out var task) && task.IsCompletedSuccessfully;

    /// <summary>
    /// The output of the read <paramref name="key"/> names, read the first time it is asked for. A read
    /// that failed or ran out of time stays so for every layer that names it; it is not read again.
    /// </summary>
    /// <param name="countKey">The key the read counts under (<see cref="ReportSpecValidator.CountKey"/>).</param>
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
    /// <see cref="ReportDatasetRequest.MaxWholeRows"/> rows. Reads are held per <see cref="ReportDatasetRequest.Services"/>,
    /// whose database context carries the reader's tenant, share categories and history clamp, so a range is only ever
    /// taken from a read the same reader made. Every row filter the repository applies is a property of the row alone,
    /// so the rows of a range inside a read are the rows a read of that range returns.
    /// </remarks>
    public async Task<IReadOnlyList<SensorGlucose>> GlucoseAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var from = AtDatabasePrecision(request.From.UtcDateTime);
        var to = AtDatabasePrecision(request.To.UtcDateTime);
        var reader = request.Services;
        if (_glucose.Find(r => ReferenceEquals(r.Reader, reader) && r.From <= from && to <= r.To) is { } held)
            return held.Slice(from, to);

        var rows = await ReadGlucoseAsync(reader.GetRequiredService<ISensorGlucoseRepository>(), from, to, cancellationToken);
        if (rows.Length > 0)
            request.ReadLog.Record("glucose", rows.Length);
        _glucose.RemoveAll(r => ReferenceEquals(r.Reader, reader) && from <= r.From && r.To <= to);
        _glucose.Add(new GlucoseRead(reader, from, to, rows));
        return rows;
    }

    /// <summary>
    /// The canonical readings over [<paramref name="from"/>, <paramref name="to"/>] in observation order, read a span
    /// and a page at a time. Each page resumes after the last row read, so a row at a span's end is read once.
    /// </summary>
    private static async Task<SensorGlucose[]> ReadGlucoseAsync(
        ISensorGlucoseRepository repository, DateTime from, DateTime to, CancellationToken cancellationToken)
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
                    start, end, null, null, ReportDatasetRequest.MaxWholeRows, descending: false,
                    afterTimestamp: last?.Timestamp, afterId: last?.Id, ct: cancellationToken,
                    streams: GlucoseStreams.Canonical)).ToList();
                rows.AddRange(page);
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
        new(at.Ticks - at.Ticks % (TimeSpan.TicksPerMillisecond / 1000), at.Kind);

    /// <summary>One read of the readings: the reader that made it, its inclusive bounds, and its rows in observation order.</summary>
    private sealed record GlucoseRead(IServiceProvider Reader, DateTime From, DateTime To, SensorGlucose[] Rows)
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
    /// The readings' analysis as <c>GET /api/v4/statistics/range-analytics</c> computes it, once per range.
    /// </summary>
    public async Task<ExtendedGlucoseAnalytics> AnalysisAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var key = Key(request);
        if (_analysis.TryGetValue(key, out var cached))
            return cached;

        var entries = await GlucoseAsync(request, cancellationToken);
        var clock = await ClockAsync(request, cancellationToken);
        var analysis = request.Services.GetRequiredService<IStatisticsService>().AnalyzeGlucoseDataExtended(
            entries, [], [], StatisticsService.WindowDays(request.From.UtcDateTime, request.To.UtcDateTime),
            request.From.UtcDateTime, request.To.UtcDateTime, Population, timeZone: clock.Zone);
        _analysis[key] = analysis;
        return analysis;
    }

    /// <summary>The tenant's clock, resolved once per run.</summary>
    public async Task<TenantClock> ClockAsync(ReportDatasetRequest request, CancellationToken cancellationToken) =>
        _clock ??= await request.Services.GetRequiredService<TenantClockResolver>().ResolveAsync(cancellationToken);

    /// <summary>
    /// The dashboard chart's payload over the request's range, without the health series, redacted
    /// for the caller as its endpoint redacts (<see cref="ChartDataReadScopeGuard"/>). Nothing is
    /// recorded here: each dataset records what it serves of it.
    /// </summary>
    public async Task<DashboardChartData> ChartAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var key = Key(request);
        if (_chart.TryGetValue(key, out var cached))
            return cached;

        var data = await request.Services.GetRequiredService<IChartDataService>().GetDashboardChartDataAsync(
            request.From.ToUnixTimeMilliseconds(), request.To.ToUnixTimeMilliseconds(), ChartIntervalMinutes,
            includeHealthSeries: false, cancellationToken);
        data = ChartDataReadScopeGuard.Redact(data, request.GrantedScopes);
        data.TrackerMarkers = [];
        _chart[key] = data;
        return data;
    }

    private static (long, long) Key(ReportDatasetRequest request) =>
        (request.From.ToUnixTimeMilliseconds(), request.To.ToUnixTimeMilliseconds());
}
