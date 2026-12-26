using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// Service for aggregating data overview statistics across all data types.
/// Provides year-level availability and day-level <see cref="Entry"/> and <see cref="Treatment"/>
/// record counts for heatmap and calendar visualization in the dashboard.
/// Days, months and years are the user's local ones, from <see cref="TenantClockResolver"/>. With no
/// timezone each report is empty and carries the reason.
/// </summary>
/// <seealso cref="IDataOverviewService"/>
/// <seealso cref="IStatisticsService"/>
/// <seealso cref="TenantClockResolver"/>
public class DataOverviewService : IDataOverviewService
{
    private readonly INocturneDbContextFactory _factory;
    private readonly TenantClockResolver _tenantClock;
    private readonly IStatisticsService _statisticsService;
    private readonly IPatientRecordRepository _patientRecords;
    private readonly InsulinDeliveryReader _insulinDelivery;
    private readonly ITenantCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<DataOverviewService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="DataOverviewService"/>.
    /// </summary>
    /// <param name="factory">Tenant-scoped DbContext factory. Each query leases a context whose
    /// per-category share visibility is carried to Row-Level Security, so public shares see only
    /// the categories they were granted.</param>
    /// <param name="tenantClock">Resolver for the tenant's local clock.</param>
    /// <param name="statisticsService">Statistics service for per-day metric aggregation.</param>
    /// <param name="patientRecords">The person's target group, which the served band edges follow.</param>
    /// <param name="insulinDelivery">Shared basal delivery and suspension reader.</param>
    /// <param name="cache">Cross-request cache for the eHbA1c timeline, keyed per year and source.</param>
    /// <param name="timeProvider">The clock for the current year and the eHbA1c window end.</param>
    /// <param name="logger">The logger instance.</param>
    public DataOverviewService(
        INocturneDbContextFactory factory,
        TenantClockResolver tenantClock,
        IStatisticsService statisticsService,
        IPatientRecordRepository patientRecords,
        InsulinDeliveryReader insulinDelivery,
        ITenantCache cache,
        TimeProvider timeProvider,
        ILogger<DataOverviewService> logger
    )
    {
        _time = timeProvider;
        _factory = factory;
        _tenantClock = tenantClock;
        _statisticsService = statisticsService;
        _patientRecords = patientRecords;
        _insulinDelivery = insulinDelivery;
        _cache = cache;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<DataOverviewYearsResponse> GetAvailableYearsAsync(
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("Getting available years for data overview");

        var extent = await GetDataExtentAsync(cancellationToken);
        var globalMin = extent.MinMills;
        var globalMax = extent.MaxMills;

        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        var years = Array.Empty<int>();
        if (clock.Zone is { } tz && globalMin.HasValue && globalMax.HasValue)
        {
            var minLocal = TimeZoneInfo.ConvertTime(
                DateTimeOffset.FromUnixTimeMilliseconds(globalMin.Value),
                tz
            );
            var maxLocal = TimeZoneInfo.ConvertTime(
                DateTimeOffset.FromUnixTimeMilliseconds(globalMax.Value),
                tz
            );

            // Some uploaders emit future-dated records, and the range is derived from a
            // bare MAX() over every table — so one bad row would otherwise stretch the
            // list to its year and open the report on a century of empty ones. Clamping
            // both ends keeps the range non-empty when every record is future-dated.
            var currentYear = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), tz).Year;
            var minYear = Math.Min(minLocal.Year, currentYear);
            var maxYear = Math.Min(maxLocal.Year, currentYear);

            years = Enumerable.Range(minYear, maxYear - minYear + 1).ToArray();
        }

        return new DataOverviewYearsResponse
        {
            Years = years,
            AvailableDataSources = extent.DataSources,
            Thresholds = _statisticsService.HourlyBandThresholds(
                await _patientRecords.GetTargetPopulationAsync(cancellationToken)),
            TimeZoneUnavailableReason = clock.Reason,
        };
    }

    /// <summary>
    /// The earliest and latest timestamp, and the data sources, across every table the overview
    /// covers.
    /// </summary>
    /// <remarks>
    /// Cached for <see cref="DataExtentLifetime"/>: the data sources are a DISTINCT over each
    /// whole table, which grows with the tenant's history, and the answer only moves when a source
    /// is added or a record lands outside the span. A new source or year can therefore appear in
    /// the report filters up to that long after its first record.
    /// </remarks>
    private Task<DataExtent> GetDataExtentAsync(CancellationToken cancellationToken) =>
        _cache.GetOrSetAsync(
            $"{TenantCacheFamily.DataOverview}:extent",
            () => ReadDataExtentAsync(cancellationToken),
            DataExtentLifetime,
            cancellationToken
        );

    private async Task<DataExtent> ReadDataExtentAsync(CancellationToken cancellationToken)
    {
        await using var context = await _factory.CreateAsync(cancellationToken);

        // Run all queries sequentially — DbContext is not thread-safe
        long? globalMin = null;
        long? globalMax = null;
        var allDataSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var table in DataOverviewTables.All)
        {
            var (min, max) = await GetMinMaxTimestamp(
                table.Timestamps(context),
                cancellationToken
            );
            if (min.HasValue && (!globalMin.HasValue || min.Value < globalMin.Value))
                globalMin = min.Value;
            if (max.HasValue && (!globalMax.HasValue || max.Value > globalMax.Value))
                globalMax = max.Value;

            if (table.Sources(context) is not { } sources)
                continue;

            foreach (var ds in await GetDistinctDataSources(sources, cancellationToken))
                allDataSources.Add(ds);
        }

        return new DataExtent
        {
            MinMills = globalMin,
            MaxMills = globalMax,
            DataSources = allDataSources.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }

    private static readonly TimeSpan DataExtentLifetime = TimeSpan.FromMinutes(10);

    /// <summary>What <see cref="GetDataExtentAsync"/> reads; cached as a whole.</summary>
    private sealed class DataExtent
    {
        public long? MinMills { get; init; }
        public long? MaxMills { get; init; }
        public string[] DataSources { get; init; } = [];
    }

    public async Task<YearSummaryResponse> GetYearSummaryAsync(
        int year,
        string[]? dataSources = null,
        CancellationToken cancellationToken = default)
    {
        var reads = new YearMetricReads();
        dataSources = dataSources?.ToArray();
        var result = new YearSummaryResponse();
        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        if (clock.Zone is not { } zone)
        {
            result.TimeZoneUnavailableReason = clock.Reason;
            return result;
        }
        reads.TimeZone = zone;

        async Task ReadDailyAsync()
        {
            try
            {
                result.DailySummary = await GetDailySummaryAsync(year, dataSources, reads, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                _logger.LogWarning(ex, "Failed to build daily summary for year {Year}", year);
            }
        }

        async Task ReadGriAsync()
        {
            try
            {
                result.GriTimeline = await GetGriTimelineAsync(year, dataSources, reads, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                _logger.LogWarning(ex, "Failed to build GRI timeline for year {Year}", year);
            }
        }
        await Task.WhenAll(ReadDailyAsync(), ReadGriAsync());
        return result;
    }

    private async Task<TenantClock> ClockAsync(YearMetricReads? reads, CancellationToken cancellationToken) =>
        reads?.TimeZone is { } zone
            ? new TenantClock(zone, null)
            : await _tenantClock.ResolveAsync(cancellationToken);

    /// <inheritdoc />
    public Task<DailySummaryResponse> GetDailySummaryAsync(
        int year,
        string[]? dataSources = null,
        CancellationToken cancellationToken = default
    ) => GetDailySummaryAsync(year, dataSources, null, cancellationToken);

    private async Task<DailySummaryResponse> GetDailySummaryAsync(
        int year,
        string[]? dataSources,
        YearMetricReads? reads,
        CancellationToken cancellationToken
    )
    {
        _logger.LogDebug(
            "Getting daily summary for year {Year}, dataSources={DataSources}",
            year,
            dataSources != null ? string.Join(",", dataSources) : "(all)"
        );

        var clock = await ClockAsync(reads, cancellationToken);
        if (clock.Zone is not { } tz)
            return new DailySummaryResponse
            {
                Year = year,
                DataSources = dataSources,
                TimeZoneUnavailableReason = clock.Reason,
            };

        await using var context = await _factory.CreateAsync(cancellationToken);

        var (startUtc, endUtc) = LocalYearBoundsUtc(year, tz);

        var dayGrouping = LocalDayGrouping.Create(year, tz);

        var hasFilter = dataSources is { Length: > 0 };

        // Dictionary keyed by date string "yyyy-MM-dd" -> DailySummaryDay
        var dayMap = new Dictionary<string, DailySummaryDay>();

        // Run all queries sequentially — DbContext is not thread-safe
        foreach (var table in DataOverviewTables.All)
        {
            var timestamps = table.TimestampsInRange(context, startUtc, endUtc, dataSources);
            if (timestamps is null)
                continue;

            await CollectCountsFromTimestampTable(
                table.CountsKey,
                timestamps,
                dayMap,
                tz,
                dayGrouping,
                cancellationToken
            );
        }

        // Glucose averages (SensorGlucose + MeterGlucose)
        await CollectGlucoseAverages(
            context,
            startUtc,
            endUtc,
            dataSources,
            hasFilter,
            dayMap,
            tz,
            _statisticsService.HourlyBandThresholds(await _patientRecords.GetTargetPopulationAsync(cancellationToken)),
            reads,
            cancellationToken
        );

        // Bolus totals (manual and algorithm boluses)
        await CollectBolusTotals(
            context,
            startUtc,
            endUtc,
            dataSources,
            hasFilter,
            dayMap,
            tz,
            reads,
            cancellationToken
        );

        // Carb totals
        await CollectCarbTotals(
            context,
            startUtc,
            endUtc,
            dataSources,
            hasFilter,
            dayMap,
            tz,
            reads,
            cancellationToken
        );

        // After every other total: a day with only scheduled basal has no row of its own
        await CollectBasalTotals(startUtc, endUtc, dataSources, dayMap, tz, reads, year, cancellationToken);

        // Compute TotalCount and TotalDailyDose for each day
        foreach (var day in dayMap.Values)
        {
            day.TotalCount = day.Counts.Values.Sum();

            if (day.TotalBolusUnits.HasValue || day.TotalBasalUnits.HasValue)
            {
                day.TotalDailyDose = ScaledRounding.Round((day.TotalBolusUnits ?? 0) + (day.TotalBasalUnits ?? 0), 2);
            }
        }

        return new DailySummaryResponse
        {
            Year = year,
            DataSources = dataSources,
            Days = dayMap.Values.OrderBy(d => d.Date).ToArray(),
        };
    }

    /// <inheritdoc />
    public Task<GriTimelineResponse> GetGriTimelineAsync(
        int year,
        string[]? dataSources = null,
        CancellationToken cancellationToken = default
    ) => GetGriTimelineAsync(year, dataSources, null, cancellationToken);

    private async Task<GriTimelineResponse> GetGriTimelineAsync(
        int year,
        string[]? dataSources,
        YearMetricReads? reads,
        CancellationToken cancellationToken
    )
    {
        _logger.LogDebug(
            "Getting GRI timeline for year {Year}, dataSources={DataSources}",
            year,
            dataSources != null ? string.Join(",", dataSources) : "(all)"
        );

        var clock = await ClockAsync(reads, cancellationToken);
        if (clock.Zone is not { } tz)
            return new GriTimelineResponse { Year = year, TimeZoneUnavailableReason = clock.Reason };

        await using var context = await _factory.CreateAsync(cancellationToken);

        var hasFilter = dataSources is { Length: > 0 };
        var periods = new List<GriTimelinePeriod>();

        // Minimum readings required for a valid GRI calculation (72 = ~6 hours of 5-min CGM data)
        const int minimumReadings = 72;

        var (startUtc, endUtc) = LocalYearBoundsUtc(year, tz);

        // --- Collect glucose readings by month (CGM + meter) ---
        var allGlucoseByMonth = new Dictionary<int, List<(DateTime Timestamp, double Mgdl, SensorRangeSide? Side)>>();

        // A failed SensorGlucose query withholds every period, for the reason given on
        // <see cref="GetEHbA1cTimelineAsync"/>.
        var sensorRead = await AccumulateMonthlyReadingsAsync(
            async () => (await SensorReadingsAsync(context, startUtc, endUtc, dataSources, cancellationToken))
                .Select(e => new { e.Timestamp, e.Mgdl, e.OutsideSensorRange }),
            r => r.Timestamp, r => (r.Timestamp, r.Mgdl, SensorGlucoseWireFields.ParseRangeSide(r.OutsideSensorRange)), allGlucoseByMonth, tz,
            "Failed to collect SensorGlucose for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.Sensor);
        if (!sensorRead)
            return new GriTimelineResponse { Year = year };

        // MeterGlucose (finger sticks)
        await AccumulateMonthlyReadingsAsync(
            () => Task.FromResult(context.MeterGlucose
                .Where(e => e.Timestamp >= startUtc && e.Timestamp < endUtc)
                .Where(e => e.Mgdl > 0 && !double.IsNaN(e.Mgdl))
                .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                .Select(e => new { e.Timestamp, e.Mgdl })),
            r => r.Timestamp, r => (r.Timestamp, r.Mgdl, null), allGlucoseByMonth, tz,
            "Failed to collect MeterGlucose for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.Meter);

        // --- Collect insulin totals by day (manual bolus, algorithm bolus, basal) ---
        var insulinByDay = new Dictionary<DateOnly, double>();
        var nowMills = _time.GetUtcNow().ToUnixTimeMilliseconds();
        // Manual boluses
        await AccumulateDailyTotalsAsync(
            context.Boluses
                .Where(e => e.Timestamp >= startUtc && e.Timestamp < endUtc && e.Insulin > 0)
                .Where(e => e.BolusKind != "Algorithm")
                .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                .ExcludeDuplicates()
                .Select(e => new BolusRow(e.Timestamp, e.Insulin, e.BolusType, e.ImmediateInsulin, e.Duration)),
            r => r.Timestamp, r => r.GivenBy(nowMills), insulinByDay, tz,
            "Failed to collect manual bolus totals for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.ManualBolus);

        // Algorithm boluses (APS SMBs)
        await AccumulateDailyTotalsAsync(
            context.Boluses
                .Where(e => e.Timestamp >= startUtc && e.Timestamp < endUtc && e.Insulin > 0)
                .Where(e => e.BolusKind == "Algorithm")
                .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                .ExcludeDuplicates()
                .Select(e => new BolusRow(e.Timestamp, e.Insulin, e.BolusType, e.ImmediateInsulin, e.Duration)),
            r => r.Timestamp, r => r.GivenBy(nowMills), insulinByDay, tz,
            "Failed to collect algorithm bolus totals for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.AlgorithmBolus);

        var basal = await TryReadYearBasalAsync(startUtc, endUtc, dataSources, reads, year, cancellationToken);
        if (basal is not null)
        {
            foreach (var (day, delivered) in BasalByDay(basal, endUtc, tz))
                insulinByDay[day] = insulinByDay.GetValueOrDefault(day) + delivered.Basal + delivered.Bolus;
        }

        // --- Collect carb totals by day ---
        var carbsByDay = new Dictionary<DateOnly, double>();
        await AccumulateDailyTotalsAsync(
            context.CarbIntakes
                .Where(e => e.Timestamp >= startUtc && e.Timestamp < endUtc && e.Carbs > 0)
                .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                .ExcludeDuplicates()
                .Select(e => new { e.Timestamp, e.Carbs }),
            r => r.Timestamp, r => r.Carbs, carbsByDay, tz,
            "Failed to collect carb totals for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.Carbs);

        // --- Group by month and compute GRI, TDD, carbs per period ---
        var today = TimestampToDate(_time.GetUtcNow().UtcDateTime, tz);
        for (var month = 1; month <= 12; month++)
        {
            var period = BuildGriPeriod(
                month, year, minimumReadings, allGlucoseByMonth, insulinByDay, carbsByDay, today);
            if (period is null)
                continue;

            var first = new DateOnly(year, month, 1);
            var end = first.AddMonths(1) < today ? first.AddMonths(1) : today;
            var (fromMills, toMills) = (LocalSlotBinning.DayStartMills(first, tz), LocalSlotBinning.DayStartMills(end, tz));
            period.IsBasalEstimated = basal?.IsEstimatedWithin(fromMills, toMills) ?? true;
            if (period.TotalDailyDose is not null)
                period.BasalScheduleMissingHours = basal?.ScheduleMissingHoursWithin(fromMills, toMills) ?? 0;
            periods.Add(period);
        }

        return new GriTimelineResponse { Year = year, Periods = periods.ToArray() };
    }

    /// <summary>
    /// The trailing window an eHbA1c estimate is drawn from, mirroring how a lab HbA1c reflects
    /// roughly the last three months of glucose exposure.
    /// </summary>
    private const int EHbA1cWindowDays = 90;

    /// <summary>
    /// Minimum raw (unweighted) reading count across the trailing window before a day's estimate is
    /// trusted enough to emit — otherwise a handful of finger-sticks could swing the estimate wildly.
    /// </summary>
    private const int EHbA1cMinimumReadings = 30;

    /// <summary>
    /// The <see cref="ITenantCache"/> families holding every cached timeline a reading at any of
    /// <paramref name="touchedUtc"/> feeds: the whole <see cref="TenantCacheFamily.EHbA1c"/> family
    /// when none is given, otherwise one per year.
    /// </summary>
    /// <remarks>
    /// Year <c>Y</c> reads local readings from <see cref="EHbA1cWindowDays"/> before 1 January of
    /// <c>Y</c> up to the end of <c>Y</c>, so a reading feeds its own local year and the year
    /// <see cref="EHbA1cWindowDays"/> later. A day either side absorbs the tenant's UTC offset and
    /// a duplicate copy stamped moments apart, whose primary may change with the write. A timestamp
    /// too near <see cref="DateTime.MinValue"/> or <see cref="DateTime.MaxValue"/> for that
    /// arithmetic clears the whole family.
    /// </remarks>
    public static IReadOnlyList<string> EHbA1cCacheFamilies(IReadOnlyCollection<DateTime> touchedUtc)
    {
        if (touchedUtc.Count == 0 || touchedUtc.Any(t =>
                t < DateTime.MinValue.AddDays(1) || t > DateTime.MaxValue.AddDays(-(EHbA1cWindowDays + 1))))
            return [TenantCacheFamily.EHbA1c];

        var years = new SortedSet<int>();
        foreach (var timestamp in touchedUtc)
        {
            var last = timestamp.AddDays(EHbA1cWindowDays + 1).Year;
            for (var year = timestamp.AddDays(-1).Year; year <= last; year++)
                years.Add(year);
        }

        return [.. years.Select(EHbA1cCacheFamily)];
    }

    /// <summary>
    /// Names how the timeline is computed. A change to it changes this, so that no timeline an earlier build cached is
    /// served.
    /// </summary>
    private const string EHbA1cFigures = "sensor-range";

    private static string EHbA1cCacheFamily(int year) => $"{TenantCacheFamily.EHbA1c}:{year}";

    /// <summary>
    /// Per-day decay ratio for the recency weighting: the largest <c>r &lt; 1</c> such that the most
    /// recent 30 days already carry half of the full 90-day weight — a smooth, per-day generalisation
    /// of the textbook "50% last month / 25% / 25%" HbA1c teaching, without computing it in three
    /// discontinuous blocks. Solving <c>(1-r^30)/(1-r^90) = 1/2</c> and substituting <c>x = r^30</c>
    /// gives <c>x^3 - 2x + 1 = 0</c>, whose non-trivial root is the golden ratio conjugate
    /// <c>x = (√5-1)/2</c>.
    /// </summary>
    private static readonly double EHbA1cDailyDecay = Math.Pow((Math.Sqrt(5) - 1) / 2, 1.0 / 30.0);

    /// <inheritdoc />
    /// <remarks>
    /// A failed SensorGlucose query fails the request rather than falling back to MeterGlucose.
    /// Fingersticks are taken at chosen moments, so their mean is not the CGM mean eHbA1c is
    /// defined over, yet a few a day clear <see cref="EHbA1cMinimumReadings"/>. A tenant whose
    /// SensorGlucose query succeeds empty is fingerstick-only and keeps its estimate.
    /// </remarks>
    public async Task<EHbA1cTimelineResponse> GetEHbA1cTimelineAsync(
        int year,
        string[]? dataSources = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Getting eHbA1c timeline for year {Year}, dataSources={DataSources}",
            year,
            dataSources != null ? string.Join(",", dataSources.Select(LogText.Sanitize)) : "(all)"
        );

        var sourceKey = dataSources is { Length: > 0 }
            ? string.Join(",", dataSources.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            : "all";
        var clock = await _tenantClock.ResolveAsync(_patientRecords, cancellationToken);
        if (clock.Zone is not { } tz)
            return new EHbA1cTimelineResponse { Year = year, TimeZoneUnavailableReason = clock.Reason };

        var cacheKey = $"{EHbA1cCacheFamily(year)}:{EHbA1cFigures}:{tz.Id}:{sourceKey}";

        return await _cache.GetOrSetAsync(
            cacheKey,
            () => BuildEHbA1cTimelineAsync(year, dataSources, tz, cancellationToken),
            cancellationToken
        );
    }

    private async Task<CacheResult<EHbA1cTimelineResponse>> BuildEHbA1cTimelineAsync(
        int year,
        string[]? dataSources,
        TimeZoneInfo tz,
        CancellationToken cancellationToken
    )
    {
        await using var context = await _factory.CreateAsync(cancellationToken);

        var hasFilter = dataSources is { Length: > 0 };

        var localYearStart = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var localYearEnd = new DateTime(year + 1, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var localRangeStart = localYearStart.AddDays(-EHbA1cWindowDays);

        var lookbackStartUtc = TimeZoneHelper.ConvertTimeToUtc(localRangeStart, tz);
        var yearEndUtc = TimeZoneHelper.ConvertTimeToUtc(localYearEnd, tz);

        var dayGrouping = LocalDayGrouping.Create(localRangeStart, localYearEnd, tz);

        var sensorDays = await ReadGlucoseDaysAsync(
            (await SensorReadingsAsync(context, lookbackStartUtc, yearEndUtc, dataSources, cancellationToken))
                .Select(e => new GlucoseReading { Timestamp = e.Timestamp, Mgdl = e.Mgdl, OutsideSensorRange = e.OutsideSensorRange }),
            dayGrouping, tz, cancellationToken);

        var allSourcesRead = true;
        List<GlucoseDay> meterDays = [];
        try
        {
            meterDays = await ReadGlucoseDaysAsync(
                context.MeterGlucose
                    .Where(e => e.Timestamp >= lookbackStartUtc && e.Timestamp < yearEndUtc)
                    .Where(e => e.Mgdl > 0 && !double.IsNaN(e.Mgdl))
                    .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                    .Select(e => new GlucoseReading { Timestamp = e.Timestamp, Mgdl = e.Mgdl, OutsideSensorRange = null }),
                dayGrouping, tz, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            allSourcesRead = false;
            _logger.LogWarning(ex, "Failed to collect MeterGlucose for eHbA1c timeline {Year}", year);
        }

        // Dense per-local-day buckets spanning the 90-day lookback plus the target year, so the
        // rolling window below is a single O(n) pass rather than a per-day re-scan.
        var totalDays = (int)(localYearEnd - localRangeStart).TotalDays;
        var dailySum = new double[totalDays];
        var dailyCount = new int[totalDays];
        var dailyBelow = new int[totalDays];
        var dailyAbove = new int[totalDays];

        foreach (var day in sensorDays.Concat(meterDays))
        {
            var dayIndex = (int)(day.Day - localRangeStart).TotalDays;
            if (dayIndex < 0 || dayIndex >= totalDays)
                continue;
            dailySum[dayIndex] += day.SumMgdl;
            dailyCount[dayIndex] += day.Count;
            dailyBelow[dayIndex] += day.Below;
            dailyAbove[dayIndex] += day.Above;
        }

        var localNow = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), tz);
        var points = BuildEHbA1cPoints(dailySum, dailyCount, localRangeStart, EHbA1cWindowDays, year, localNow.Date, dailyBelow, dailyAbove);
        var response = new EHbA1cTimelineResponse { Year = year, Points = points, SensorReadingCount = sensorDays.Sum(d => d.Count), MeterReadingCount = meterDays.Sum(d => d.Count) };

        // Caching a partial timeline would blank the missing source for the whole TTL below.
        if (!allSourcesRead)
            return new CacheResult<EHbA1cTimelineResponse>(response, null);

        var isCurrentYear = year == localNow.Year;
        // A sensor or meter glucose write through the V4 repositories clears the years its readings
        // reach or leave (EHbA1cCacheFamilies), and a bulk delete or a stream walk that changed a
        // reading (GlucoseStreamWalk) clears every year; the TTL bounds any other write.
        var ttl = isCurrentYear ? TimeSpan.FromHours(1) : TimeSpan.FromDays(14);
        return new CacheResult<EHbA1cTimelineResponse>(response, ttl);
    }

    private sealed class GlucoseReading
    {
        public DateTime Timestamp { get; init; }
        public double Mgdl { get; init; }
        public string? OutsideSensorRange { get; init; }
    }

    /// <summary>The readings of one local day, named by its midnight.</summary>
    private sealed record GlucoseDay(DateTime Day, double SumMgdl, int Count, int Below, int Above);

    private const string BelowRange = nameof(SensorRangeSide.Below);
    private const string AboveRange = nameof(SensorRangeSide.Above);

    /// <summary>
    /// Sums <paramref name="readings"/> by local day: in the database where <paramref name="dayGrouping"/> can name the
    /// days, else here.
    /// </summary>
    private static async Task<List<GlucoseDay>> ReadGlucoseDaysAsync(
        IQueryable<GlucoseReading> readings,
        Expression<Func<DateTime, DateTime>>? dayGrouping,
        TimeZoneInfo tz,
        CancellationToken cancellationToken)
    {
        if (dayGrouping is null)
            return (await readings.ToListAsync(cancellationToken))
                .GroupBy(r => TimestampToDate(r.Timestamp, tz).ToDateTime(TimeOnly.MinValue))
                .Select(g => new GlucoseDay(
                    g.Key, g.Sum(r => r.Mgdl), g.Count(),
                    g.Count(r => r.OutsideSensorRange == BelowRange), g.Count(r => r.OutsideSensorRange == AboveRange)))
                .ToList();

        var reading = Expression.Parameter(typeof(GlucoseReading), "reading");
        var day = Expression.Lambda<Func<GlucoseReading, DateTime>>(
            ReplacingExpressionVisitor.Replace(
                dayGrouping.Parameters[0],
                Expression.Property(reading, nameof(GlucoseReading.Timestamp)),
                dayGrouping.Body),
            reading);
        return await readings.GroupBy(day)
            .Select(g => new GlucoseDay(
                    g.Key, g.Sum(r => r.Mgdl), g.Count(),
                    g.Count(r => r.OutsideSensorRange == BelowRange), g.Count(r => r.OutsideSensorRange == AboveRange)))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Builds one eHbA1c point per day in <paramref name="year"/> whose trailing
    /// <paramref name="windowDays"/>-day window has at least <see cref="EHbA1cMinimumReadings"/>
    /// readings. <paramref name="dailySum"/>/<paramref name="dailyCount"/> are dense arrays (index 0
    /// = <paramref name="rangeStart"/>) covering the lookback window plus the target year, in local
    /// calendar days.
    /// </summary>
    /// <remarks>
    /// The weighted rolling sums are built with a linear recurrence — <c>weightedSum(i) = dailySum(i)
    /// + r*weightedSum(i-1) - r^windowDays*dailySum(i-windowDays)</c> — so the whole timeline is a
    /// single O(n) pass instead of re-summing a 90-day window per day. Internal for the test
    /// assembly; not part of the service's contract.
    /// </remarks>
    internal static EHbA1cPoint[] BuildEHbA1cPoints(
        double[] dailySum,
        int[] dailyCount,
        DateTime rangeStart,
        int windowDays,
        int year,
        DateTime maxDate,
        int[]? dailyBelow = null,
        int[]? dailyAbove = null
    )
    {
        var totalDays = dailySum.Length;

        // Prefix sums for the *raw* (unweighted) window — used only to gate whether a day has
        // enough data, independent of the recency weighting below.
        var prefixSum = new int[totalDays + 1];
        var prefixDaysWithData = new int[totalDays + 1];
        for (var i = 0; i < totalDays; i++)
        {
            prefixSum[i + 1] = prefixSum[i] + dailyCount[i];
            prefixDaysWithData[i + 1] = prefixDaysWithData[i] + (dailyCount[i] > 0 ? 1 : 0);
        }

        static int[] RunningTotals(int[]? daily, int days)
        {
            var totals = new int[days + 1];
            for (var i = 0; i < days && daily is not null; i++)
                totals[i + 1] = totals[i] + daily[i];
            return totals;
        }

        var belowTotals = RunningTotals(dailyBelow, totalDays);
        var aboveTotals = RunningTotals(dailyAbove, totalDays);

        var weightedSum = new double[totalDays];
        var weightedCount = new double[totalDays];
        var r = EHbA1cDailyDecay;
        var rWindow = Math.Pow(r, windowDays);
        for (var i = 0; i < totalDays; i++)
        {
            var prevWeightedSum = i > 0 ? weightedSum[i - 1] : 0.0;
            var prevWeightedCount = i > 0 ? weightedCount[i - 1] : 0.0;
            var agedOutIndex = i - windowDays;
            var agedOutSum = agedOutIndex >= 0 ? dailySum[agedOutIndex] : 0.0;
            var agedOutCount = agedOutIndex >= 0 ? dailyCount[agedOutIndex] : 0;

            weightedSum[i] = dailySum[i] + r * prevWeightedSum - rWindow * agedOutSum;
            weightedCount[i] = dailyCount[i] + r * prevWeightedCount - rWindow * agedOutCount;
        }

        var points = new List<EHbA1cPoint>();
        var yearStartIndex = (int)(new DateTime(year, 1, 1) - rangeStart).TotalDays;
        var daysInYear = DateTime.IsLeapYear(year) ? 366 : 365;

        for (var k = 0; k < daysInYear; k++)
        {
            var i = yearStartIndex + k;
            if (i < 0 || i >= totalDays)
                continue;

            // A day within 90 days of today still has a full trailing window of real data even
            // though the day itself hasn't happened yet — skip it rather than project a value.
            if (rangeStart.AddDays(i) > maxDate)
                continue;

            var windowStart = Math.Max(0, i - windowDays + 1);
            var rawCount = prefixSum[i + 1] - prefixSum[windowStart];
            if (rawCount < EHbA1cMinimumReadings)
                continue;

            var daysWithData = prefixDaysWithData[i + 1] - prefixDaysWithData[windowStart];
            var weightedMeanMgdl = weightedSum[i] / weightedCount[i];
            var estimatedA1c = GlucoseStatistics.EstimatedA1C(weightedMeanMgdl);

            points.Add(
                new EHbA1cPoint
                {
                    Date = rangeStart.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    EstimatedA1cPercent = ScaledRounding.Round(estimatedA1c, 2),
                    WeightedAverageGlucoseMgdl = ScaledRounding.Round(weightedMeanMgdl, 1),
                    OutsideSensorRange = SensorRangeShare.Of(
                        belowTotals[i + 1] - belowTotals[windowStart],
                        aboveTotals[i + 1] - aboveTotals[windowStart],
                        rawCount),
                    ReadingCount = rawCount,
                    DaysWithData = daysWithData,
                }
            );
        }

        return points.ToArray();
    }

    /// <summary>
    /// The half-open UTC interval covering <paramref name="year"/> in <paramref name="tz"/>, so a
    /// year runs from local midnight to local midnight rather than from midnight UTC.
    /// </summary>
    private static (DateTime StartUtc, DateTime EndUtc) LocalYearBoundsUtc(int year, TimeZoneInfo tz)
    {
        var localYearStart = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var localNextYearStart = new DateTime(year + 1, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        return (
            TimeZoneHelper.ConvertTimeToUtc(localYearStart, tz),
            TimeZoneHelper.ConvertTimeToUtc(localNextYearStart, tz)
        );
    }

    /// <summary>
    /// Local month (1-12) for a UTC timestamp, in the user's time zone.
    /// </summary>
    private static int TimestampToMonth(DateTime utcTimestamp, TimeZoneInfo tz)
    {
        var utcDto = new DateTimeOffset(utcTimestamp, TimeSpan.Zero);
        var local = TimeZoneInfo.ConvertTime(utcDto, tz);
        return local.Month;
    }

    /// <summary>
    /// Builds and materializes a timestamped/valued query and appends each reading to its month's bucket.
    /// A failure to build or run the query is logged, leaves the accumulator untouched and returns false.
    /// </summary>
    private async Task<bool> AccumulateMonthlyReadingsAsync<T>(
        Func<Task<IQueryable<T>>> query,
        Func<T, DateTime> timestampSelector,
        Func<T, (DateTime Timestamp, double Mgdl, SensorRangeSide? Side)> readingSelector,
        Dictionary<int, List<(DateTime Timestamp, double Mgdl, SensorRangeSide? Side)>> readingsByMonth,
        TimeZoneInfo tz,
        string failureMessage,
        int year,
        CancellationToken cancellationToken,
        YearMetricReads? reads,
        YearMetricSource source)
    {
        try
        {
            var rows = await (await query()).ReadMetricRowsAsync(reads, source, cancellationToken);
            foreach (var row in rows)
            {
                var month = TimestampToMonth(timestampSelector(row), tz);
                if (!readingsByMonth.TryGetValue(month, out var list))
                {
                    list = new List<(DateTime Timestamp, double Mgdl, SensorRangeSide? Side)>();
                    readingsByMonth[month] = list;
                }
                list.Add(readingSelector(row));
            }
            return true;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, failureMessage, year);
            return false;
        }
    }

    /// <summary>
    /// Materializes a timestamped/valued query and sums positive values into per-day totals.
    /// Non-positive values are ignored. A query failure is logged and leaves the accumulator untouched.
    /// </summary>
    private async Task AccumulateDailyTotalsAsync<T>(
        IQueryable<T> query,
        Func<T, DateTime> timestampSelector,
        Func<T, double> valueSelector,
        Dictionary<DateOnly, double> totalsByDay,
        TimeZoneInfo tz,
        string failureMessage,
        int year,
        CancellationToken cancellationToken,
        YearMetricReads? reads,
        YearMetricSource source)
    {
        try
        {
            var rows = await query.ReadMetricRowsAsync(reads, source, cancellationToken);
            foreach (var row in rows)
            {
                var value = valueSelector(row);
                if (value <= 0)
                    continue;
                var day = TimestampToDate(timestampSelector(row), tz);
                totalsByDay[day] = totalsByDay.GetValueOrDefault(day) + value;
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, failureMessage, year);
        }
    }

    /// <summary>
    /// Time in range over the covered minutes of <paramref name="readings"/> at <paramref name="thresholds"/>,
    /// or at the consensus edges when it is null. The daily summary passes the edges of the person's target
    /// group, so a day's time in range is judged as its band is. The GRI timeline passes null: the Glycemia
    /// Risk Index is defined on the fixed consensus edges (54, 70, 180, 250), whatever the group.
    /// </summary>
    private TimeInRangeMetrics TimeInRangeOf(
        IEnumerable<(DateTime Timestamp, double Mgdl, SensorRangeSide? Side)> readings,
        GlycemicThresholds? thresholds) =>
        _statisticsService.CalculateTimeInRange(
            readings.Select(reading => new SensorGlucose { Timestamp = reading.Timestamp, Mgdl = reading.Mgdl, OutsideSensorRange = reading.Side }),
            thresholds);

    /// <summary>
    /// Builds one month's GRI timeline period, or null when the month has fewer than
    /// <paramref name="minimumReadings"/> glucose readings. Values that are not readings are
    /// dropped before anything is counted, so they reach neither a zone nor the denominator — see
    /// <see cref="GlucoseStatistics.IsReading"/>. The zones are shares of the time the readings
    /// cover, not of their count. Insulin and carbs are averaged over the days before
    /// <paramref name="today"/> (<see cref="StatisticsService.CompleteDayAverage"/>). Internal for the test
    /// assembly; not part of the service's contract.
    /// </summary>
    internal GriTimelinePeriod? BuildGriPeriod(
        int month,
        int year,
        int minimumReadings,
        Dictionary<int, List<(DateTime Timestamp, double Mgdl, SensorRangeSide? Side)>> allGlucoseByMonth,
        Dictionary<DateOnly, double> insulinByDay,
        Dictionary<DateOnly, double> carbsByDay,
        DateOnly today)
    {
        if (!allGlucoseByMonth.TryGetValue(month, out var monthValues))
            return null;

        var glucoseReadings = monthValues.Where(reading => GlucoseStatistics.IsReading(reading.Mgdl)).ToList();
        if (glucoseReadings.Count < minimumReadings)
            return null;

        var totalCount = glucoseReadings.Count;
        var timeInRange = TimeInRangeOf(glucoseReadings, null);

        var gri = _statisticsService.CalculateGRI(timeInRange);
        var averageGlucose = ScaledRounding.Round(glucoseReadings.Average(reading => reading.Mgdl), 1);

        var firstDay = new DateOnly(year, month, 1);
        var days = Enumerable.Range(0, DateTime.DaysInMonth(year, month)).Select(firstDay.AddDays).ToList();
        double? DailyAverage(Dictionary<DateOnly, double> totalsByDay, int decimals) =>
            StatisticsService.CompleteDayAverage(days.Select(d => (d, totalsByDay.GetValueOrDefault(d))), today) is { } average
                ? ScaledRounding.Round(average, decimals)
                : null;

        return new GriTimelinePeriod
        {
            PeriodStart = firstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            PeriodEnd = days[^1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Gri = gri,
            AverageGlucoseMgdl = averageGlucose,
            OutsideSensorRange = timeInRange.OutsideSensorRange,
            TotalDailyDose = DailyAverage(insulinByDay, 2),
            AverageDailyCarbs = DailyAverage(carbsByDay, 1),
            ReadingCount = totalCount,
        };
    }

    /// <summary>
    /// Gets min and max from an IQueryable of nullable DateTimes (V4 entities), converting to mills.
    /// </summary>
    private async Task<(long? Min, long? Max)> GetMinMaxTimestamp(
        IQueryable<DateTime?> timestampQuery,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var min = await timestampQuery.MinAsync(cancellationToken);
            var max = await timestampQuery.MaxAsync(cancellationToken);
            return (
                min.HasValue
                    ? min.Value.ToMills()
                    : null,
                max.HasValue
                    ? max.Value.ToMills()
                    : null
            );
        }
        catch (InvalidOperationException)
        {
            return (null, null);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to get min/max timestamp from table");
            return (null, null);
        }
    }

    /// <summary>
    /// Gets distinct non-null data source values from a query, with exception handling.
    /// </summary>
    private async Task<List<string>> GetDistinctDataSources(
        IQueryable<string> dataSourceQuery,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await dataSourceQuery.Distinct().ToListAsync(cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to get distinct data sources from table");
            return [];
        }
    }

    /// <summary>
    /// Collects glucose averages from SensorGlucose and MeterGlucose. A failed SensorGlucose query
    /// withholds every average rather than falling back to MeterGlucose, for the reason given on
    /// <see cref="GetEHbA1cTimelineAsync"/>.
    /// </summary>
    private async Task CollectGlucoseAverages(
        NocturneDbContext context,
        DateTime startUtc,
        DateTime endUtc,
        string[]? dataSources,
        bool hasFilter,
        Dictionary<string, DailySummaryDay> dayMap,
        TimeZoneInfo tz,
        GlycemicThresholds thresholds,
        YearMetricReads? reads,
        CancellationToken cancellationToken
    )
    {
        // Collect readings from multiple sources independently
        var allReadings = new List<(DateTime Timestamp, double Mgdl, SensorRangeSide? Side)>();

        // SensorGlucose (CGM) - V4 entity uses Timestamp
        try
        {
            var sensorReadings = await (await SensorReadingsAsync(context, startUtc, endUtc, dataSources, cancellationToken))
                .Select(e => new { e.Timestamp, e.Mgdl, e.OutsideSensorRange })
                .ReadMetricRowsAsync(reads, YearMetricSource.Sensor, cancellationToken);

            allReadings.AddRange(sensorReadings.Select(r => (r.Timestamp, r.Mgdl, SensorGlucoseWireFields.ParseRangeSide(r.OutsideSensorRange))));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect glucose averages from SensorGlucose");
            return;
        }

        // MeterGlucose (finger sticks) - V4 entity uses Timestamp
        try
        {
            var meterReadings = await context
                .MeterGlucose.Where(e => e.Timestamp >= startUtc && e.Timestamp < endUtc)
                .Where(e => e.Mgdl > 0 && !double.IsNaN(e.Mgdl))
                .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                .Select(e => new { e.Timestamp, e.Mgdl })
                .ReadMetricRowsAsync(reads, YearMetricSource.Meter, cancellationToken);

            allReadings.AddRange(meterReadings.Select(r => (r.Timestamp, r.Mgdl, (SensorRangeSide?)null)));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect glucose averages from MeterGlucose");
        }

        if (allReadings.Count == 0)
        {
            _logger.LogDebug(
                "No glucose readings found for year range {StartUtc}-{EndUtc}",
                startUtc,
                endUtc
            );
            return;
        }

        // Group by date and compute daily averages + time in range
        var grouped = allReadings
            .Where(r => GlucoseStatistics.IsReading(r.Mgdl))
            .GroupBy(r => TimestampToDate(r.Timestamp, tz))
            .Select(g =>
            {
                var readings = g.ToList();
                var timeInRange = TimeInRangeOf(readings, thresholds);
                return new
                {
                    Date = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    AvgMgdl = readings.Average(r => r.Mgdl),
                    TimeInRangePercent = ScaledRounding.Round(timeInRange.Percentages.Target, 1),
                    timeInRange.OutsideSensorRange,
                };
            });

        foreach (var group in grouped)
        {
            if (!dayMap.TryGetValue(group.Date, out var day))
            {
                day = new DailySummaryDay { Date = group.Date };
                dayMap[group.Date] = day;
            }

            day.AverageGlucoseMgdl = ScaledRounding.Round(group.AvgMgdl, 1);
            day.TimeInRangePercent = group.TimeInRangePercent;
            day.OutsideSensorRange = group.OutsideSensorRange;
        }
    }

    /// <summary>What a day's insulin total reads of a stored bolus.</summary>
    private sealed record BolusRow(
        DateTime Timestamp, double Insulin, string? BolusType, double? ImmediateInsulin, double? Duration)
    {
        /// <summary>The units it gave by <paramref name="nowMills"/>, as <see cref="InsulinDeliveryReader.GivenSoFar"/> counts them.</summary>
        internal double GivenBy(long nowMills) =>
            Enum.TryParse<Core.Models.V4.BolusType>(BolusType, out var type)
                ? BolusDelivery.GivenBy(
                    new Bolus
                    {
                        Timestamp = Timestamp,
                        Insulin = Insulin,
                        BolusType = type,
                        ImmediateInsulin = ImmediateInsulin,
                        Duration = Duration,
                    },
                    nowMills).Insulin
                : Insulin;
    }

    /// <summary>
    /// Collects bolus insulin totals from the Boluses table (manual and algorithm boluses).
    /// </summary>
    private async Task CollectBolusTotals(
        NocturneDbContext context,
        DateTime startUtc,
        DateTime endUtc,
        string[]? dataSources,
        bool hasFilter,
        Dictionary<string, DailySummaryDay> dayMap,
        TimeZoneInfo tz,
        YearMetricReads? reads,
        CancellationToken cancellationToken
    )
    {
        var nowMills = _time.GetUtcNow().ToUnixTimeMilliseconds();

        // Manual bolus records
        try
        {
            var bolusRecords = await context
                .Boluses.Where(e =>
                    e.Timestamp >= startUtc && e.Timestamp < endUtc && e.Insulin > 0
                )
                .Where(e => e.BolusKind != "Algorithm")
                .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                .ExcludeDuplicates()
                .Select(e => new BolusRow(e.Timestamp, e.Insulin, e.BolusType, e.ImmediateInsulin, e.Duration))
                .ReadMetricRowsAsync(reads, YearMetricSource.ManualBolus, cancellationToken);

            if (bolusRecords.Count > 0)
            {
                var grouped = bolusRecords
                    .GroupBy(r => TimestampToDate(r.Timestamp, tz))
                    .Select(g => new { Date = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), BolusUnits = g.Sum(r => r.GivenBy(nowMills)) });

                foreach (var group in grouped)
                {
                    if (!dayMap.TryGetValue(group.Date, out var day))
                    {
                        day = new DailySummaryDay { Date = group.Date };
                        dayMap[group.Date] = day;
                    }

                    if (group.BolusUnits > 0)
                        day.TotalBolusUnits = ScaledRounding.Round(group.BolusUnits, 2);
                }
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect bolus insulin totals");
        }

        // Algorithm bolus records (APS-delivered SMBs)
        try
        {
            var algorithmBolusRecords = await context
                .Boluses.Where(e =>
                    e.Timestamp >= startUtc && e.Timestamp < endUtc && e.Insulin > 0
                )
                .Where(e => e.BolusKind == "Algorithm")
                .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                .ExcludeDuplicates()
                .Select(e => new BolusRow(e.Timestamp, e.Insulin, e.BolusType, e.ImmediateInsulin, e.Duration))
                .ReadMetricRowsAsync(reads, YearMetricSource.AlgorithmBolus, cancellationToken);

            if (algorithmBolusRecords.Count > 0)
            {
                var grouped = algorithmBolusRecords
                    .GroupBy(r => TimestampToDate(r.Timestamp, tz))
                    .Select(g => new { Date = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), BolusUnits = g.Sum(r => r.GivenBy(nowMills)) });

                foreach (var group in grouped)
                {
                    if (!dayMap.TryGetValue(group.Date, out var day))
                    {
                        day = new DailySummaryDay { Date = group.Date };
                        dayMap[group.Date] = day;
                    }

                    day.TotalBolusUnits = ScaledRounding.Round(
                        (day.TotalBolusUnits ?? 0) + group.BolusUnits,
                        2
                    );
                }
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect bolus insulin from algorithm boluses");
        }
    }

    /// <summary>
    /// Adds each day's basal, and the extended boluses recorded as temp basals, to <paramref name="dayMap"/>, and says for
    /// every day whether its basal is exact. A day that holds only schedule, and nothing recorded, gets no row.
    /// </summary>
    private async Task CollectBasalTotals(
        DateTime startUtc,
        DateTime endUtc,
        string[]? dataSources,
        Dictionary<string, DailySummaryDay> dayMap,
        TimeZoneInfo tz,
        YearMetricReads? reads,
        int year,
        CancellationToken cancellationToken
    )
    {
        var basal = await TryReadYearBasalAsync(startUtc, endUtc, dataSources, reads, year, cancellationToken);
        if (basal is not null)
        {
            foreach (var (date, delivered) in BasalByDay(basal, endUtc, tz))
            {
                var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (!dayMap.TryGetValue(key, out var day))
                {
                    if (!delivered.Recorded)
                        continue;
                    day = new DailySummaryDay { Date = key };
                    dayMap[key] = day;
                }

                if (delivered.Basal > 0)
                    day.TotalBasalUnits = ScaledRounding.Round(delivered.Basal, 2);
                if (delivered.Bolus > 0)
                    day.TotalBolusUnits = ScaledRounding.Round((day.TotalBolusUnits ?? 0) + delivered.Bolus, 2);
            }
        }

        foreach (var day in dayMap.Values)
        {
            var date = DateOnly.ParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var (start, end) = (LocalSlotBinning.DayStartMills(date, tz), LocalSlotBinning.DayStartMills(date.AddDays(1), tz));
            day.IsBasalEstimated = basal?.IsEstimatedWithin(start, end) ?? true;
            day.BasalScheduleMissingHours = basal?.ScheduleMissingHoursWithin(start, end) ?? 0;
        }
    }

    /// <summary>
    /// The basal delivered over the year, read once for a combined request, or null when a read failed. The schedule has
    /// no data source, so a report of some sources counts none.
    /// </summary>
    private async Task<DeliveredBasal?> TryReadYearBasalAsync(
        DateTime startUtc,
        DateTime endUtc,
        string[]? dataSources,
        YearMetricReads? reads,
        int year,
        CancellationToken cancellationToken)
    {
        var hasFilter = dataSources is { Length: > 0 };

        async Task<DeliveredBasal> ReadAsync() => await _insulinDelivery.DeliverAsync(
            await _insulinDelivery.ReadBasalOfSourcesAsync(startUtc, endUtc, hasFilter ? dataSources : null, cancellationToken),
            startUtc,
            endUtc,
            hasFilter ? BasalScheduleAccess.NotReadable : _insulinDelivery.ScheduleOver(startUtc, endUtc),
            cancellationToken);

        try
        {
            return reads is null
                ? await ReadAsync()
                : await reads.ReadAsync(ReadAsync, YearMetricSource.Basal, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect basal totals for year {Year}", year);
            return null;
        }
    }

    /// <summary>One local day's basal and extended bolus units, and whether any of it was recorded rather than scheduled.</summary>
    private readonly record struct BasalDay(double Basal, double Bolus, bool Recorded);

    private static Dictionary<DateOnly, BasalDay> BasalByDay(DeliveredBasal basal, DateTime endUtc, TimeZoneInfo tz)
    {
        var days = new Dictionary<DateOnly, BasalDay>();

        void Add(long mills, double basalUnits, double bolusUnits, bool recorded)
        {
            var date = LocalSlotBinning.LocalDay(mills, tz);
            var day = days.GetValueOrDefault(date);
            days[date] = new BasalDay(day.Basal + basalUnits, day.Bolus + bolusUnits, day.Recorded || recorded);
        }

        foreach (var part in StatisticsService.ByLocalDay(basal.Pieces, tz))
            Add(part.StartMills, part.Basal, part.Bolus, !part.FromSchedule);
        foreach (var dose in basal.InjectionsGiven.Where(i => i.Units > 0 && i.Timestamp < endUtc))
            Add(dose.Mills, dose.Units, 0, recorded: true);
        return days;
    }

    /// <summary>
    /// The CGM readings a year figure counts, of one stream: with no source asked for, the canonical one, since two CGMs
    /// worn together are one person's glucose. The sources asked for are read as they are, because all of a source's
    /// readings may be of the secondary stream.
    /// </summary>
    private static async Task<IQueryable<SensorGlucoseEntity>> SensorReadingsAsync(
        NocturneDbContext context, DateTime startUtc, DateTime endUtc, string[]? dataSources, CancellationToken cancellationToken)
    {
        var readings = context.SensorGlucose
            .Where(e => e.Timestamp >= startUtc && e.Timestamp < endUtc)
            .Where(e => e.Mgdl > 0 && !double.IsNaN(e.Mgdl));
        readings = dataSources is { Length: > 0 }
            ? readings.Where(e => dataSources.Contains(e.DataSource!))
            : readings.Where(e => !e.IsSecondaryStream);
        return readings
            .ExcludeDuplicates()
            .CountedInStatistics(await StatisticsExclusions.ReadAsync(context, cancellationToken));
    }

    /// <summary>
    /// Collects total carbs consumed per day from the CarbIntakes table.
    /// </summary>
    private async Task CollectCarbTotals(
        NocturneDbContext context,
        DateTime startUtc,
        DateTime endUtc,
        string[]? dataSources,
        bool hasFilter,
        Dictionary<string, DailySummaryDay> dayMap,
        TimeZoneInfo tz,
        YearMetricReads? reads,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var carbRecords = await context
                .CarbIntakes.Where(e =>
                    e.Timestamp >= startUtc && e.Timestamp < endUtc && e.Carbs > 0
                )
                .Where(e => !hasFilter || dataSources!.Contains(e.DataSource!))
                .ExcludeDuplicates()
                .Select(e => new { e.Timestamp, e.Carbs })
                .ReadMetricRowsAsync(reads, YearMetricSource.Carbs, cancellationToken);

            if (carbRecords.Count == 0)
                return;

            var grouped = carbRecords
                .GroupBy(r => TimestampToDate(r.Timestamp, tz))
                .Select(g => new { Date = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), TotalCarbs = g.Sum(r => r.Carbs) });

            foreach (var group in grouped)
            {
                if (!dayMap.TryGetValue(group.Date, out var day))
                {
                    day = new DailySummaryDay { Date = group.Date };
                    dayMap[group.Date] = day;
                }

                day.TotalCarbs = ScaledRounding.Round(group.TotalCarbs, 1);
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect carb totals");
        }
    }

    private static DateOnly TimestampToDate(DateTime timestamp, TimeZoneInfo tz)
    {
        var utcDto = new DateTimeOffset(timestamp, TimeSpan.Zero);
        var local = TimeZoneInfo.ConvertTime(utcDto, tz);
        return DateOnly.FromDateTime(local.DateTime);
    }

    private async Task CollectCountsFromTimestampTable(
        string dataType,
        IQueryable<DateTime> timestampQuery,
        Dictionary<string, DailySummaryDay> dayMap,
        TimeZoneInfo tz,
        Expression<Func<DateTime, DateTime>>? dayGrouping,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var counts = dayGrouping is not null
                ? await timestampQuery.GroupBy(dayGrouping)
                    .Select(group => new { Day = group.Key, Count = group.Count() })
                    .ToListAsync(cancellationToken)
                : (await timestampQuery.ToListAsync(cancellationToken))
                    .GroupBy(timestamp => TimestampToDate(timestamp, tz))
                    .Select(group => new
                    {
                        Day = group.Key.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                        Count = group.Count(),
                    }).ToList();

            var grouped = counts.Select(group => new
            {
                Date = group.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                group.Count,
            });

            foreach (var group in grouped)
            {
                if (!dayMap.TryGetValue(group.Date, out var day))
                {
                    day = new DailySummaryDay { Date = group.Date };
                    dayMap[group.Date] = day;
                }

                day.Counts.TryGetValue(dataType, out var existing);
                day.Counts[dataType] = existing + group.Count;
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect counts for {DataType}", dataType);
        }
    }
}
