using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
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
    private readonly IDataOverviewReader _reader;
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
    /// <param name="reader">The stored records the reports are built from.</param>
    /// <param name="tenantClock">Resolver for the tenant's local clock.</param>
    /// <param name="statisticsService">Statistics service for per-day metric aggregation.</param>
    /// <param name="patientRecords">The person's target group, which the served band edges follow.</param>
    /// <param name="insulinDelivery">Shared basal delivery and suspension reader.</param>
    /// <param name="cache">Cross-request cache for the eHbA1c timeline, keyed per year and source.</param>
    /// <param name="timeProvider">The clock for the current year and the eHbA1c window end.</param>
    /// <param name="logger">The logger instance.</param>
    public DataOverviewService(
        IDataOverviewReader reader,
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
        _reader = reader;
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
    private Task<DataOverviewExtent> GetDataExtentAsync(CancellationToken cancellationToken) =>
        _cache.GetOrSetAsync(
            $"{TenantCacheFamily.DataOverview}:extent",
            () => _reader.ReadExtentAsync(cancellationToken),
            DataExtentLifetime,
            cancellationToken
        );

    private static readonly TimeSpan DataExtentLifetime = TimeSpan.FromMinutes(10);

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

        await using var stored = await _reader.OpenAsync(cancellationToken);

        var period = LocalYear(year, tz, dataSources);

        // Dictionary keyed by date string "yyyy-MM-dd" -> DailySummaryDay
        var dayMap = new Dictionary<string, DailySummaryDay>();

        foreach (var type in await stored.CountByDayAsync(
            period, DaysOf(LocalDayGrouping.Create(year, tz), tz), cancellationToken))
        {
            foreach (var (date, count) in type.Days)
                DayOf(dayMap, date).Counts[type.DataType] = count;
        }

        // Glucose averages (SensorGlucose + MeterGlucose)
        await CollectGlucoseAverages(
            stored,
            period,
            dayMap,
            tz,
            _statisticsService.HourlyBandThresholds(await _patientRecords.GetTargetPopulationAsync(cancellationToken)),
            reads,
            cancellationToken
        );

        // Bolus totals (manual and algorithm boluses)
        await CollectBolusTotals(
            stored,
            period,
            dayMap,
            tz,
            reads,
            cancellationToken
        );

        // Carb totals
        await CollectCarbTotals(
            stored,
            period,
            dayMap,
            tz,
            reads,
            cancellationToken
        );

        // After every other total: a day with only scheduled basal has no row of its own
        await CollectBasalTotals(period, dayMap, tz, reads, year, cancellationToken);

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

        await using var stored = await _reader.OpenAsync(cancellationToken);

        var periods = new List<GriTimelinePeriod>();

        // Minimum readings required for a valid GRI calculation (72 = ~6 hours of 5-min CGM data)
        const int minimumReadings = 72;

        var wholeYear = LocalYear(year, tz, dataSources);

        // --- Collect glucose readings by month (CGM + meter) ---
        var allGlucoseByMonth = new Dictionary<int, List<OverviewReading>>();

        // A failed SensorGlucose query withholds every period, for the reason given on
        // <see cref="GetEHbA1cTimelineAsync"/>.
        var sensorRead = await AccumulateMonthlyReadingsAsync(
            () => stored.ReadSensorAsync(wholeYear, cancellationToken), allGlucoseByMonth, tz,
            "Failed to collect SensorGlucose for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.Sensor);
        if (!sensorRead)
            return new GriTimelineResponse { Year = year };

        // MeterGlucose (finger sticks)
        await AccumulateMonthlyReadingsAsync(
            () => stored.ReadMeterAsync(wholeYear, cancellationToken), allGlucoseByMonth, tz,
            "Failed to collect MeterGlucose for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.Meter);

        // --- Collect insulin totals by day (manual bolus, algorithm bolus, basal) ---
        var insulinByDay = new Dictionary<DateOnly, double>();
        var nowMills = _time.GetUtcNow().ToUnixTimeMilliseconds();
        await AccumulateDailyTotalsAsync(
            () => stored.ReadBolusesAsync(wholeYear, algorithm: false, cancellationToken),
            r => r.Timestamp, r => GivenBy(r, nowMills), insulinByDay, tz,
            "Failed to collect manual bolus totals for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.ManualBolus);

        await AccumulateDailyTotalsAsync(
            () => stored.ReadBolusesAsync(wholeYear, algorithm: true, cancellationToken),
            r => r.Timestamp, r => GivenBy(r, nowMills), insulinByDay, tz,
            "Failed to collect algorithm bolus totals for GRI year {Year}", year, cancellationToken, reads, YearMetricSource.AlgorithmBolus);

        var basal = await TryReadYearBasalAsync(wholeYear, reads, year, cancellationToken);
        var bolusDays = insulinByDay.Keys.ToHashSet();
        if (basal is not null)
        {
            foreach (var (day, delivered) in BasalByDay(basal, wholeYear.EndUtc, tz))
                insulinByDay[day] = insulinByDay.GetValueOrDefault(day) + delivered.Basal + delivered.Bolus;
        }

        // --- Collect carb totals by day ---
        var carbsByDay = new Dictionary<DateOnly, double>();
        await AccumulateDailyTotalsAsync(
            () => stored.ReadCarbsAsync(wholeYear, cancellationToken),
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
            if (basal?.RecordedWithin(fromMills, toMills) != true && !bolusDays.Concat(carbsByDay.Keys).Any(d => d >= first && d < end))
                period.TotalDailyDose = null;
            if (period.TotalDailyDose is not null)
            {
                period.BasalScheduleMissingHours = basal?.ScheduleMissingHoursWithin(fromMills, toMills) ?? 0;
                period.BasalScheduleWithheldHours = basal?.ScheduleWithheldHoursWithin(fromMills, toMills) ?? 0;
            }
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

        var named = dataSources is { Length: > 0 }
            ? dataSources.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            : null;
        var clock = await _tenantClock.ResolveAsync(_patientRecords, cancellationToken);
        if (clock.Zone is not { } tz)
            return new EHbA1cTimelineResponse { Year = year, TimeZoneUnavailableReason = clock.Reason };

        var longest = await LongestEHbA1cLifetimeAsync(named, cancellationToken);
        if (longest == TimeSpan.Zero)
            return (await BuildEHbA1cTimelineAsync(year, named, tz, longest, cancellationToken)).Value;

        // The names are encoded, so no source's name can spell the key of another selection.
        var sourceKey = named is null ? "all" : $"of:{JsonSerializer.Serialize(named)}";
        var cacheKey = $"{EHbA1cCacheFamily(year)}:{EHbA1cFigures}:{tz.Id}:{sourceKey}";

        return await _cache.GetOrSetAsync(
            cacheKey,
            () => BuildEHbA1cTimelineAsync(year, named, tz, longest, cancellationToken),
            cancellationToken
        );
    }

    /// <summary>
    /// How long a timeline of <paramref name="named"/> may stay cached: whole weeks for every source or a single
    /// one of the site's, minutes for a selection of several, and not at all when the site has no such source.
    /// </summary>
    private async Task<TimeSpan> LongestEHbA1cLifetimeAsync(string[]? named, CancellationToken cancellationToken)
    {
        if (named is null)
            return TimeSpan.MaxValue;

        var known = (await GetDataExtentAsync(cancellationToken)).DataSources;
        if (named.Except(known, StringComparer.Ordinal).Any())
            return TimeSpan.Zero;

        return named.Length == 1 ? TimeSpan.MaxValue : TimeSpan.FromMinutes(5);
    }

    private async Task<CacheResult<EHbA1cTimelineResponse>> BuildEHbA1cTimelineAsync(
        int year,
        string[]? dataSources,
        TimeZoneInfo tz,
        TimeSpan longest,
        CancellationToken cancellationToken
    )
    {
        await using var stored = await _reader.OpenAsync(cancellationToken);

        var localYearStart = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var localYearEnd = new DateTime(year + 1, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var localRangeStart = localYearStart.AddDays(-EHbA1cWindowDays);

        var lookback = LocalPeriod(localRangeStart, localYearEnd, tz, dataSources);
        var days = DaysOf(LocalDayGrouping.Create(localRangeStart, localYearEnd, tz), tz);

        var sensorDays = await stored.SumSensorByDayAsync(lookback, days, cancellationToken);

        var allSourcesRead = true;
        IReadOnlyList<GlucoseDaySum> meterDays = [];
        try
        {
            meterDays = await stored.SumMeterByDayAsync(lookback, days, cancellationToken);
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
            var dayIndex = day.Day.DayNumber - DateOnly.FromDateTime(localRangeStart).DayNumber;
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
        return new CacheResult<EHbA1cTimelineResponse>(response, ttl < longest ? ttl : longest);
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

    /// <summary><paramref name="year"/> from local midnight to local midnight rather than from midnight UTC.</summary>
    private static DataOverviewPeriod LocalYear(int year, TimeZoneInfo tz, string[]? dataSources) =>
        LocalPeriod(new DateTime(year, 1, 1), new DateTime(year + 1, 1, 1), tz, dataSources);

    private static DataOverviewPeriod LocalPeriod(DateTime localStart, DateTime localEnd, TimeZoneInfo tz, string[]? dataSources) =>
        new(TimeZoneHelper.ConvertTimeToUtc(localStart, tz), TimeZoneHelper.ConvertTimeToUtc(localEnd, tz), dataSources);

    private static OverviewDays DaysOf(Expression<Func<DateTime, DateTime>>? grouping, TimeZoneInfo tz) =>
        new(grouping, timestamp => TimestampToDate(timestamp, tz));

    private static string DayKey(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The day of <paramref name="dayMap"/> for <paramref name="date"/>, added when it has none.</summary>
    private static DailySummaryDay DayOf(Dictionary<string, DailySummaryDay> dayMap, DateOnly date)
    {
        var key = DayKey(date);
        if (!dayMap.TryGetValue(key, out var day))
            dayMap[key] = day = new DailySummaryDay { Date = key };
        return day;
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
    /// Reads glucose and appends each reading to its month's bucket. A failed read is logged, leaves the accumulator untouched and returns false.
    /// </summary>
    private async Task<bool> AccumulateMonthlyReadingsAsync(
        Func<Task<IReadOnlyList<OverviewReading>>> read,
        Dictionary<int, List<OverviewReading>> readingsByMonth,
        TimeZoneInfo tz,
        string failureMessage,
        int year,
        CancellationToken cancellationToken,
        YearMetricReads? reads,
        YearMetricSource source)
    {
        try
        {
            foreach (var reading in await YearMetricReads.ReadAsync(reads, read, source, cancellationToken))
            {
                var month = TimestampToMonth(reading.Timestamp, tz);
                if (!readingsByMonth.TryGetValue(month, out var list))
                    readingsByMonth[month] = list = [];
                list.Add(reading);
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
    /// Reads timestamped values and sums the positive ones into per-day totals. A failed read is logged and leaves the accumulator untouched.
    /// </summary>
    private async Task AccumulateDailyTotalsAsync<T>(
        Func<Task<IReadOnlyList<T>>> read,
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
            foreach (var row in await YearMetricReads.ReadAsync(reads, read, source, cancellationToken))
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
        IEnumerable<OverviewReading> readings,
        GlycemicThresholds? thresholds) =>
        _statisticsService.CalculateTimeInRange(
            readings.Select(reading => new SensorGlucose { Timestamp = reading.Timestamp, Mgdl = reading.Mgdl, OutsideSensorRange = reading.OutsideSensorRange }),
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
        Dictionary<int, List<OverviewReading>> allGlucoseByMonth,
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
    /// Collects glucose averages from SensorGlucose and MeterGlucose. A failed SensorGlucose query
    /// withholds every average rather than falling back to MeterGlucose, for the reason given on
    /// <see cref="GetEHbA1cTimelineAsync"/>.
    /// </summary>
    private async Task CollectGlucoseAverages(
        IDataOverviewReads stored,
        DataOverviewPeriod period,
        Dictionary<string, DailySummaryDay> dayMap,
        TimeZoneInfo tz,
        GlycemicThresholds thresholds,
        YearMetricReads? reads,
        CancellationToken cancellationToken
    )
    {
        // Collect readings from multiple sources independently
        var allReadings = new List<OverviewReading>();

        // SensorGlucose (CGM) - V4 entity uses Timestamp
        try
        {
            allReadings.AddRange(await YearMetricReads.ReadAsync(
                reads, () => stored.ReadSensorAsync(period, cancellationToken), YearMetricSource.Sensor, cancellationToken));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect glucose averages from SensorGlucose");
            return;
        }

        // MeterGlucose (finger sticks) - V4 entity uses Timestamp
        try
        {
            allReadings.AddRange(await YearMetricReads.ReadAsync(
                reads, () => stored.ReadMeterAsync(period, cancellationToken), YearMetricSource.Meter, cancellationToken));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect glucose averages from MeterGlucose");
        }

        if (allReadings.Count == 0)
        {
            _logger.LogDebug(
                "No glucose readings found for year range {StartUtc}-{EndUtc}",
                period.StartUtc,
                period.EndUtc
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
                    Date = g.Key,
                    AvgMgdl = readings.Average(r => r.Mgdl),
                    TimeInRangePercent = ScaledRounding.Round(timeInRange.Percentages.Target, 1),
                    timeInRange.OutsideSensorRange,
                };
            });

        foreach (var group in grouped)
        {
            var day = DayOf(dayMap, group.Date);
            day.AverageGlucoseMgdl = ScaledRounding.Round(group.AvgMgdl, 1);
            day.TimeInRangePercent = group.TimeInRangePercent;
            day.OutsideSensorRange = group.OutsideSensorRange;
        }
    }

    /// <summary>The units <paramref name="bolus"/> gave by <paramref name="nowMills"/>, as <see cref="InsulinDeliveryReader.GivenSoFar"/> counts them.</summary>
    private static double GivenBy(OverviewBolus bolus, long nowMills) =>
        bolus.Type is { } type
            ? BolusDelivery.GivenBy(
                new Bolus
                {
                    Timestamp = bolus.Timestamp,
                    Insulin = bolus.Insulin,
                    BolusType = type,
                    ImmediateInsulin = bolus.ImmediateInsulin,
                    Duration = bolus.Duration,
                },
                nowMills).Insulin
            : bolus.Insulin;

    /// <summary>
    /// Collects bolus insulin totals from the Boluses table (manual and algorithm boluses).
    /// </summary>
    private async Task CollectBolusTotals(
        IDataOverviewReads stored,
        DataOverviewPeriod period,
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
            var boluses = await YearMetricReads.ReadAsync(
                reads, () => stored.ReadBolusesAsync(period, algorithm: false, cancellationToken), YearMetricSource.ManualBolus, cancellationToken);
            foreach (var group in boluses.GroupBy(r => TimestampToDate(r.Timestamp, tz)))
            {
                var day = DayOf(dayMap, group.Key);
                var units = group.Sum(r => GivenBy(r, nowMills));
                if (units > 0)
                    day.TotalBolusUnits = ScaledRounding.Round(units, 2);
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect bolus insulin totals");
        }

        // Algorithm bolus records (APS-delivered SMBs)
        try
        {
            var boluses = await YearMetricReads.ReadAsync(
                reads, () => stored.ReadBolusesAsync(period, algorithm: true, cancellationToken), YearMetricSource.AlgorithmBolus, cancellationToken);
            foreach (var group in boluses.GroupBy(r => TimestampToDate(r.Timestamp, tz)))
            {
                var day = DayOf(dayMap, group.Key);
                day.TotalBolusUnits = ScaledRounding.Round((day.TotalBolusUnits ?? 0) + group.Sum(r => GivenBy(r, nowMills)), 2);
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect bolus insulin from algorithm boluses");
        }
    }

    /// <summary>
    /// Adds each day's basal, and the extended boluses recorded as temp basals, to <paramref name="dayMap"/>, and says for
    /// every day whether its basal is exact. A day that holds only schedule, and nothing recorded, gets no basal.
    /// </summary>
    private async Task CollectBasalTotals(
        DataOverviewPeriod period,
        Dictionary<string, DailySummaryDay> dayMap,
        TimeZoneInfo tz,
        YearMetricReads? reads,
        int year,
        CancellationToken cancellationToken
    )
    {
        var basal = await TryReadYearBasalAsync(period, reads, year, cancellationToken);
        if (basal is not null)
        {
            foreach (var (date, delivered) in BasalByDay(basal, period.EndUtc, tz))
            {
                if (!Recorded(dayMap.GetValueOrDefault(DayKey(date)), date))
                    continue;

                var day = DayOf(dayMap, date);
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
            if (!Recorded(day, date))
                continue;
            day.BasalScheduleMissingHours = basal?.ScheduleMissingHoursWithin(start, end) ?? 0;
            day.BasalScheduleWithheldHours = basal?.ScheduleWithheldHoursWithin(start, end) ?? 0;
        }

        // As InsulinDeliveryReader.RecordedWithin, which takes the records; here their day totals are at hand.
        bool Recorded(DailySummaryDay? day, DateOnly date) =>
            day is { TotalBolusUnits: not null } or { TotalCarbs: not null }
            || basal?.RecordedWithin(
                LocalSlotBinning.DayStartMills(date, tz), LocalSlotBinning.DayStartMills(date.AddDays(1), tz)) == true;
    }

    /// <summary>
    /// The basal delivered over the year, read once for a combined request, or null when a read failed. The schedule has
    /// no data source, so a report of some sources counts none.
    /// </summary>
    private async Task<DeliveredBasal?> TryReadYearBasalAsync(
        DataOverviewPeriod period,
        YearMetricReads? reads,
        int year,
        CancellationToken cancellationToken)
    {
        var (startUtc, endUtc, dataSources) = period;
        var hasFilter = dataSources is { Length: > 0 };

        async Task<DeliveredBasal> ReadAsync() => await _insulinDelivery.DeliverAsync(
            await _insulinDelivery.ReadBasalOfSourcesAsync(startUtc, endUtc, hasFilter ? dataSources : null, cancellationToken),
            startUtc,
            endUtc,
            hasFilter ? BasalScheduleAccess.NotReadable : _insulinDelivery.ScheduleOver(startUtc, endUtc),
            cancellationToken);

        try
        {
            return await YearMetricReads.ReadAsync(reads, ReadAsync, YearMetricSource.Basal, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to collect basal totals for year {Year}", year);
            return null;
        }
    }

    /// <summary>One local day's basal and extended bolus units.</summary>
    private readonly record struct BasalDay(double Basal, double Bolus);

    private static Dictionary<DateOnly, BasalDay> BasalByDay(DeliveredBasal basal, DateTime endUtc, TimeZoneInfo tz)
    {
        var days = new Dictionary<DateOnly, BasalDay>();

        void Add(long mills, double basalUnits, double bolusUnits)
        {
            var date = LocalSlotBinning.LocalDay(mills, tz);
            var day = days.GetValueOrDefault(date);
            days[date] = new BasalDay(day.Basal + basalUnits, day.Bolus + bolusUnits);
        }

        foreach (var part in StatisticsService.ByLocalDay(basal.Pieces, tz))
            Add(part.StartMills, part.Basal, part.Bolus);
        foreach (var dose in basal.InjectionsGiven.Where(i => i.Units > 0 && i.Timestamp < endUtc))
            Add(dose.Mills, dose.Units, 0);
        return days;
    }

    /// <summary>
    /// Collects total carbs consumed per day from the CarbIntakes table.
    /// </summary>
    private async Task CollectCarbTotals(
        IDataOverviewReads stored,
        DataOverviewPeriod period,
        Dictionary<string, DailySummaryDay> dayMap,
        TimeZoneInfo tz,
        YearMetricReads? reads,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var carbs = await YearMetricReads.ReadAsync(
                reads, () => stored.ReadCarbsAsync(period, cancellationToken), YearMetricSource.Carbs, cancellationToken);
            foreach (var group in carbs.GroupBy(r => TimestampToDate(r.Timestamp, tz)))
                DayOf(dayMap, group.Key).TotalCarbs = ScaledRounding.Round(group.Sum(r => r.Carbs), 1);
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
}
