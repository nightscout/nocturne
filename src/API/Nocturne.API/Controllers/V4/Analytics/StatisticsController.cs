using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.Core.Clinical.Devices;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Glucose and treatment statistics: time in range, glycemic variability, GMI, GRI, basal and bolus
/// ratios, AID system metrics, unit conversion and clinical targets.
/// </summary>
/// <remarks>
/// <c>GET /periods</c> caches for five minutes through <see cref="ITenantCache"/>;
/// <c>GET /range-analytics</c>, <c>GET /period-comparison</c>, <c>GET /weekday-averages</c>,
/// <c>GET /hourly-patterns</c> and <c>GET /time-in-range-trend</c> carry a 60-second client-only <see cref="ResponseCacheAttribute"/>. No other action caches.
///
/// Repositories create their own DbContext per call from <c>INocturneDbContextFactory</c>, so
/// independent reads within one request are issued together under <c>Task.WhenAll</c>.
/// </remarks>
/// <seealso cref="IStatisticsService"/>
/// <seealso cref="ISensorGlucoseRepository"/>
/// <seealso cref="ICarbIntakeRepository"/>
/// <seealso cref="AidSystemMetricsReader"/>
/// <seealso cref="RangeAnalyticsReader"/>
/// <seealso cref="InsulinDeliveryReader"/>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/[controller]")]
[Produces("application/json")]
[RequestSizeLimit(StatisticsController.ComputeBodyLimitBytes)]
[JsonBodyItems(StatisticsController.ComputeBodyItems)]
public class StatisticsController : ControllerBase
{
    /// <summary>
    /// Body ceiling for every action here that computes over a caller-supplied collection. A client may
    /// post a year of readings in one body, so the bound is set by the longest range a report covers
    /// rather than by a typical request.
    /// </summary>
    public const int ComputeBodyLimitBytes = 100 * 1024 * 1024;

    /// <summary>
    /// List items in such a body, over all its lists: more than a year of 1-minute values (527,040), which a
    /// body of plain numbers can hold. A body of records reaches
    /// <see cref="Filters.JsonBodySizeFilter.MaxObjects"/> first.
    /// </summary>
    public const int ComputeBodyItems = 1_000_000;

    private readonly IStatisticsService _statisticsService;
    private readonly ITenantCache _cache;
    private readonly IStateSpanRepository _stateSpanRepository;
    private readonly ISensorGlucoseRepository _sensorGlucoseRepository;
    private readonly ICarbIntakeRepository _carbIntakeRepository;
    private readonly AidSystemMetricsReader _aidSystemMetrics;
    private readonly RangeAnalyticsReader _rangeAnalytics;
    private readonly InsulinDeliveryReader _insulinDelivery;
    private readonly PunchCardReader _punchCard;
    private readonly TimeInRangeTrendReader _timeInRangeTrend;
    private readonly IDeviceEventRepository _deviceEventRepository;
    private readonly TenantClockResolver _tenantClock;
    private readonly ITenantGlucoseUnits _glucoseUnits;
    private readonly TimeProvider _timeProvider;
    private readonly IPatientRecordRepository _patientRecords;

    public StatisticsController(
        IStatisticsService statisticsService,
        ITenantCache cache,
        IStateSpanRepository stateSpanRepository,
        ISensorGlucoseRepository sensorGlucoseRepository,
        ICarbIntakeRepository carbIntakeRepository,
        AidSystemMetricsReader aidSystemMetrics,
        RangeAnalyticsReader rangeAnalytics,
        InsulinDeliveryReader insulinDelivery,
        PunchCardReader punchCard,
        TimeInRangeTrendReader timeInRangeTrend,
        IDeviceEventRepository deviceEventRepository,
        TenantClockResolver tenantClock,
        ITenantGlucoseUnits glucoseUnits,
        TimeProvider timeProvider,
        IPatientRecordRepository patientRecords
    )
    {
        _statisticsService = statisticsService;
        _cache = cache;
        _stateSpanRepository = stateSpanRepository;
        _sensorGlucoseRepository = sensorGlucoseRepository;
        _carbIntakeRepository = carbIntakeRepository;
        _aidSystemMetrics = aidSystemMetrics;
        _rangeAnalytics = rangeAnalytics;
        _insulinDelivery = insulinDelivery;
        _punchCard = punchCard;
        _timeInRangeTrend = timeInRangeTrend;
        _deviceEventRepository = deviceEventRepository;
        _timeProvider = timeProvider;
        _patientRecords = patientRecords;
        _tenantClock = tenantClock;
        _glucoseUnits = glucoseUnits;
    }

    private long UntilMills(DateTime endUtc) =>
        StatisticsService.UntilMills(endUtc, _timeProvider.GetUtcNow());

    private async Task<IEnumerable<SensorGlucose>> CountedAsync(IEnumerable<SensorGlucose> posted, CancellationToken ct)
    {
        IReadOnlyCollection<SensorGlucose> readings = [.. posted];
        return StatisticsReadings.Counted(readings, await DataExclusionTime.ReadAsync(_stateSpanRepository, readings, ct));
    }

    /// <summary>
    /// Calculate basic glucose statistics from provided glucose values
    /// </summary>
    /// <param name="values">Array of glucose values in mg/dL</param>
    /// <returns>Basic glucose statistics including mean, median, percentiles, etc.</returns>
    [HttpPost("basic-stats")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<BasicGlucoseStats> CalculateBasicStats([FromBody] double[] values)
    {
        var result = _statisticsService.CalculateBasicStats(values);
        return Ok(result);
    }

    /// <summary>
    /// Calculate comprehensive glycemic variability metrics
    /// </summary>
    /// <param name="request">Request containing glucose values and entries</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Comprehensive glycemic variability metrics, or no content for fewer than two values</returns>
    [HttpPost("glycemic-variability")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<GlycemicVariability>> CalculateGlycemicVariability(
        [FromBody] GlycemicVariabilityRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        var result = _statisticsService.CalculateGlycemicVariability(
            request.Values,
            await CountedAsync(request.Entries, cancellationToken),
            clock.Zone
        );
        if (result == null)
        {
            return NoContent();
        }
        result.TimeZoneUnavailableReason = clock.Reason;
        return Ok(result);
    }

    /// <summary>
    /// Calculate time in range metrics, judged by the person's target group
    /// </summary>
    /// <param name="request">Request containing entries</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Time in range metrics including percentages, durations, and episodes</returns>
    [HttpPost("time-in-range")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<TimeInRangeMetrics>> CalculateTimeInRange(
        [FromBody] TimeInRangeRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var result = _statisticsService.CalculateTimeInRange(
            await CountedAsync(request.Entries, cancellationToken),
            _statisticsService.HourlyBandThresholds(await _patientRecords.GetTargetPopulationAsync(cancellationToken))
        );
        return Ok(result);
    }

    /// <summary>
    /// Calculate glucose distribution across configurable bins
    /// </summary>
    /// <param name="request">Request containing entries and optional bins</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Collection of distribution data points</returns>
    [HttpPost("glucose-distribution")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<IEnumerable<DistributionDataPoint>>> CalculateGlucoseDistribution(
        [FromBody] GlucoseDistributionRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var result = _statisticsService.CalculateGlucoseDistribution(
            await CountedAsync(request.Entries, cancellationToken),
            request.Bins
        );
        return Ok(result);
    }

    /// <summary>
    /// Calculate averaged statistics for each hour of the day (0-23), on the tenant's local clock
    /// </summary>
    /// <param name="entries">Array of sensor glucose readings</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Collection of averaged statistics for each hour</returns>
    [HttpPost("averaged-stats")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<IEnumerable<AveragedStats>>> CalculateAveragedStats(
        [FromBody] SensorGlucose[] entries,
        CancellationToken cancellationToken = default
    )
    {
        if (await this.ValidateEachAsync(entries, "Sensor glucose", cancellationToken) is { } rejected)
            return rejected;

        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        return Ok(_statisticsService.CalculateAveragedStats(await CountedAsync(entries, cancellationToken), clock.Zone));
    }

    /// <summary>
    /// Calculate treatment summary for a collection of boluses and carb intakes
    /// </summary>
    /// <param name="request">Request containing boluses and carb intakes</param>
    /// <returns>Treatment summary with totals and counts</returns>
    [HttpPost("treatment-summary")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<TreatmentSummary> CalculateTreatmentSummary(
        [FromBody] TreatmentSummaryRequest request
    )
    {
        var result = _statisticsService.CalculateTreatmentSummary(
            request.Boluses ?? Enumerable.Empty<Bolus>(),
            request.CarbIntakes ?? Enumerable.Empty<CarbIntake>(),
            dayCount: request.DayCount ?? 1
        );
        return Ok(result);
    }

    /// <summary>
    /// Calculate overall averages across multiple days
    /// </summary>
    /// <param name="dailyDataPoints">Array of daily data points</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Overall averages or null if no data</returns>
    [HttpPost("overall-averages")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<OverallAverages>> CalculateOverallAverages(
        [FromBody] DayData[] dailyDataPoints,
        CancellationToken cancellationToken = default
    )
    {
        if (await this.ValidateEachAsync(dailyDataPoints, "Daily data point", cancellationToken) is { } rejected)
            return rejected;

        var result = _statisticsService.CalculateOverallAverages(dailyDataPoints);
        if (result == null)
        {
            return NoContent();
        }
        return Ok(result);
    }

    /// <summary>
    /// Master glucose analytics function that calculates comprehensive metrics
    /// </summary>
    /// <param name="request">Request containing sensor glucose readings, boluses, and carb intakes. The result is judged by the person's target group.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Comprehensive glucose analytics</returns>
    [HttpPost("comprehensive-analytics")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<GlucoseAnalytics>> AnalyzeGlucoseData(
        [FromBody] GlucoseAnalyticsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        var result = _statisticsService.AnalyzeGlucoseData(
            await CountedAsync(request.Entries, cancellationToken),
            request.Boluses ?? Enumerable.Empty<Bolus>(),
            request.CarbIntakes ?? Enumerable.Empty<CarbIntake>(),
            StatisticsService.ClinicalMinimumDays,
            await _patientRecords.GetTargetPopulationAsync(cancellationToken),
            timeZone: clock.Zone
        );
        return Ok(clock.Annotate(result));
    }

    /// <summary>
    /// Extended glucose analytics including GMI, GRI, and clinical target assessment
    /// </summary>
    /// <param name="request">Request containing sensor glucose readings, boluses, carb intakes, and an optional population type</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Extended glucose analytics with modern clinical metrics</returns>
    [HttpPost("extended-analytics")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<ExtendedGlucoseAnalytics>> AnalyzeGlucoseDataExtended(
        [FromBody] ExtendedGlucoseAnalyticsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        var result = _statisticsService.AnalyzeGlucoseDataExtended(
            await CountedAsync(request.Entries, cancellationToken),
            request.Boluses ?? Enumerable.Empty<Bolus>(),
            request.CarbIntakes ?? Enumerable.Empty<CarbIntake>(),
            request.StartDate is { } start && request.EndDate is { } end
                ? StatisticsService.WindowDays(start, end)
                : StatisticsService.ClinicalMinimumDays,
            request.StartDate?.AsUtc(),
            request.EndDate?.AsUtc(),
            request.Population ?? await _patientRecords.GetTargetPopulationAsync(cancellationToken),
            clock.Zone
        );
        return Ok(clock.Annotate(
            result,
            request.StartDate is { } from && request.EndDate is { } to
                ? StatisticsService.WindowDays(from, to, clock.Zone)
                : null));
    }

    /// <summary>
    /// Extended glucose analytics for a date range, computed server-side. Fetches glucose,
    /// manual boluses, and carb intakes for the window from the database and runs
    /// <see cref="IStatisticsService.AnalyzeGlucoseDataExtended"/> plus
    /// <see cref="IStatisticsService.CalculateAveragedStats"/>. The target range schedule is withheld
    /// without <c>therapy.read</c> (<see cref="RangeAnalyticsReadScopeGuard"/>).
    /// </summary>
    /// <param name="startDate">Start of the window (inclusive, UTC).</param>
    /// <param name="endDate">End of the window (exclusive, UTC).</param>
    /// <param name="population">Diabetes population for clinical target assessment. Defaults to the person's target group.</param>
    /// <param name="patientDeviceId">Restricts glucose to readings from this one patient device,
    /// in place of the canonical stream selected across all devices. Boluses and carb intakes are
    /// not filtered.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The extended analytics and time-of-day averaged stats for the window.</returns>
    [HttpGet("range-analytics")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    public async Task<ActionResult<ReportAnalysisResult>> GetRangeAnalytics(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] DiabetesPopulation? population = null,
        [FromQuery] Guid? patientDeviceId = null,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectDateSpan(startDate, endDate) is { } overlong)
            return overlong;

        return Ok(RangeAnalyticsReadScopeGuard.Redact(
            await _rangeAnalytics.ReadAsync(
                startDate, endDate, population ?? await _patientRecords.GetTargetPopulationAsync(cancellationToken), patientDeviceId, cancellationToken),
            HttpContext.GetGrantedScopes()));
    }

    /// <summary>
    /// Two periods' glucose and insulin figures side by side, with each metric's change from the
    /// first period to the second. Reads each period through
    /// <see cref="RangeAnalyticsReader.ReadWithInsulinDeliveryAsync"/>, and states the change per
    /// <see cref="PeriodComparisonCalculator"/>.
    /// </summary>
    /// <param name="startDateA">Start of the first period (inclusive, UTC).</param>
    /// <param name="endDateA">End of the first period (exclusive, UTC).</param>
    /// <param name="startDateB">Start of the second period (inclusive, UTC).</param>
    /// <param name="endDateB">End of the second period (exclusive, UTC).</param>
    /// <param name="units">The units glucose metrics are served in. Defaults to the tenant's.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Each period's data flag and time in range, and every metric's values, change and percent change.</returns>
    [HttpGet("period-comparison")]
    [RequireScope(Scope.ReportsRead)]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    public async Task<ActionResult<PeriodComparison>> GetPeriodComparison(
        [FromQuery] DateTime startDateA,
        [FromQuery] DateTime endDateA,
        [FromQuery] DateTime startDateB,
        [FromQuery] DateTime endDateB,
        [FromQuery] GlucoseUnit? units = null,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectDateSpan(startDateA, endDateA) is { } overlongA)
            return overlongA;
        if (this.RejectDateSpan(startDateB, endDateB) is { } overlongB)
            return overlongB;

        var population = await _patientRecords.GetTargetPopulationAsync(cancellationToken);
        var periodA = _rangeAnalytics.ReadWithInsulinDeliveryAsync(startDateA, endDateA, population, cancellationToken);
        var periodB = _rangeAnalytics.ReadWithInsulinDeliveryAsync(startDateB, endDateB, population, cancellationToken);
        var resolvedUnits = units is { } requested
            ? Task.FromResult(requested)
            : TenantGlucoseUnitAsync(cancellationToken);

        await Task.WhenAll(periodA, periodB, resolvedUnits);

        var (analysisA, insulinA) = await periodA;
        var (analysisB, insulinB) = await periodB;
        return Ok(PeriodComparisonCalculator.Build(
            new(analysisA, insulinA),
            new(analysisB, insulinB),
            await resolvedUnits));
    }

    private async Task<GlucoseUnit> TenantGlucoseUnitAsync(CancellationToken cancellationToken) =>
        await _glucoseUnits.UsesMmolAsync(cancellationToken)
            ? GlucoseUnit.Mmol
            : GlucoseUnit.MgDl;

    /// <summary>
    /// Mean glucose per weekday in each five-minute slot of the day for a date range, bucketed on
    /// the tenant's local clock. Backs the week-to-week report.
    /// </summary>
    /// <param name="startDate">Start of the window (inclusive, UTC).</param>
    /// <param name="endDate">End of the window (exclusive, UTC).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The populated slots in time-of-day order, or no slots and why when the tenant has no timezone.</returns>
    [HttpGet("weekday-averages")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    public async Task<ActionResult<WeekdayAveragesResponse>> GetWeekdayAverages(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var (rejected, window) = await this.ResolveAnalyticsWindowAsync(startDate, endDate, _tenantClock, cancellationToken);
        if (rejected is not null)
            return rejected;
        if (window.Clock.Zone is not { } tz)
            return Ok(new WeekdayAveragesResponse { TimeZoneUnavailableReason = window.Clock.Reason });

        var entries = (await RangeAnalyticsReader.ReadGlucoseAsync(
            _sensorGlucoseRepository, window.StartUtc, window.EndUtc, cancellationToken)).ToList();

        return Ok(new WeekdayAveragesResponse
        {
            Slots = _statisticsService.CalculateWeekdayAverages(entries, tz).ToList(),
            OutsideSensorRange = _statisticsService.CalculateTimeInRange(entries).OutsideSensorRange,
        });
    }

    /// <summary>
    /// Which hours of the day go best and worst for a date range, bucketed on the tenant's local
    /// clock. Backs the hourly-patterns report.
    /// </summary>
    /// <param name="startDate">Start of the window (inclusive, UTC).</param>
    /// <param name="endDate">End of the window (exclusive, UTC).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Every hour's figures plus the ranked best, worst and most-below-range hours.</returns>
    [HttpGet("hourly-patterns")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    public async Task<ActionResult<HourlyPatterns>> GetHourlyPatterns(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var (rejected, window) = await this.ResolveAnalyticsWindowAsync(startDate, endDate, _tenantClock, cancellationToken);
        if (rejected is not null)
            return rejected;

        var entries = (await RangeAnalyticsReader.ReadGlucoseAsync(
            _sensorGlucoseRepository, window.StartUtc, window.EndUtc, cancellationToken)).ToList();

        var patterns = _statisticsService.CalculateHourlyPatterns(entries, window.Clock.Zone);
        patterns.TimeZoneUnavailableReason = window.Clock.Reason;
        return Ok(patterns);
    }

    /// <summary>
    /// Time in range, CV and SD for each day, week or month up to today, on the tenant's calendar. Backs the
    /// Trends report. The first bucket is the earliest that starts within the period, so only the last can be partial.
    /// </summary>
    /// <param name="period">How far back from today the buckets go.</param>
    /// <param name="bucketSize">What each bucket covers. A day only for a period of up to three months.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The buckets, oldest first, or none and why when the tenant has no timezone.</returns>
    [HttpGet("time-in-range-trend")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    public async Task<ActionResult<TimeInRangeTrend>> GetTimeInRangeTrend(
        [FromQuery] TrendPeriod period = TrendPeriod.ThreeMonths,
        [FromQuery] TrendBucketSize bucketSize = TrendBucketSize.Week,
        CancellationToken cancellationToken = default
    )
    {
        if (!TimeInRangeTrendReader.Allows(period, bucketSize))
            return this.BadRequestProblem("Daily buckets are available for a period of up to three months.");

        return Ok(await _timeInRangeTrend.ReadAsync(period, bucketSize, cancellationToken));
    }

    /// <summary>
    /// Calculate Glucose Management Indicator (GMI)
    /// </summary>
    /// <param name="meanGlucose">Mean glucose in mg/dL</param>
    /// <returns>GMI with value and interpretation</returns>
    [HttpGet("gmi/{meanGlucose:double}")]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<GlucoseManagementIndicator> CalculateGMI(double meanGlucose)
    {
        var result = _statisticsService.CalculateGMI(meanGlucose);
        return Ok(result);
    }

    /// <summary>
    /// Calculate Glycemia Risk Index (GRI) from time in range metrics
    /// </summary>
    /// <param name="timeInRange">Time in range metrics</param>
    /// <returns>GRI with score, zone, and interpretation</returns>
    [HttpPost("gri")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<GlycemicRiskIndex> CalculateGRI([FromBody] TimeInRangeMetrics timeInRange)
    {
        var result = _statisticsService.CalculateGRI(timeInRange);
        return Ok(result);
    }

    /// <summary>
    /// Assess glucose data against the clinical targets of the person's target group
    /// </summary>
    /// <param name="request">Request containing the analytics to assess</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Clinical target assessment with actionable insights</returns>
    [HttpPost("clinical-assessment")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<ClinicalTargetAssessment>> AssessAgainstTargets(
        [FromBody] ClinicalAssessmentRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var result = _statisticsService.AssessAgainstTargets(
            request.Analytics,
            await _patientRecords.GetTargetPopulationAsync(cancellationToken)
        );
        return Ok(result);
    }

    /// <summary>
    /// Assess data sufficiency for a valid clinical report
    /// </summary>
    /// <param name="request">Request containing entries and optional period settings</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Data sufficiency assessment, counting days with data on the tenant's local calendar (UTC when it has no zone)</returns>
    [HttpPost("data-sufficiency")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<DataSufficiencyAssessment>> AssessDataSufficiency(
        [FromBody] DataSufficiencyRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        var result = _statisticsService.AssessDataSufficiency(
            await CountedAsync(request.Entries, cancellationToken),
            request.Days,
            request.ExpectedReadingsPerDay,
            clock.Zone
        );
        result.TimeZoneUnavailableReason = clock.Reason;
        return Ok(result);
    }

    /// <summary>
    /// Get clinical targets for a specific diabetes population
    /// </summary>
    /// <param name="population">Population type: Type1Adult (0), Elderly (3), Pregnancy (4) or PregnancyType1 (5), by name or number</param>
    /// <returns>Clinical targets for the specified population</returns>
    [HttpGet("clinical-targets/{population}")]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<ClinicalTargets> GetClinicalTargets(DiabetesPopulation population)
    {
        var result = ClinicalTargets.ForPopulation(population);
        return Ok(result);
    }

    /// <summary>
    /// Calculate estimated A1C from average glucose
    /// </summary>
    /// <param name="averageGlucose">Average glucose in mg/dL</param>
    /// <returns>Estimated A1C percentage</returns>
    [HttpGet("estimated-a1c/{averageGlucose:double}")]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<double> CalculateEstimatedA1C(double averageGlucose)
    {
        var result = _statisticsService.CalculateEstimatedA1C(averageGlucose);
        return Ok(result);
    }

    /// <summary>
    /// Convert mg/dL to mmol/L
    /// </summary>
    /// <param name="mgdl">Glucose value in mg/dL</param>
    /// <returns>Glucose value in mmol/L</returns>
    [HttpGet("convert/mgdl-to-mmol/{mgdl:double}")]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<double> MgdlToMMOL(double mgdl)
    {
        var result = GlucoseUnits.FromMgdl(mgdl, GlucoseUnit.Mmol);
        return Ok(result);
    }

    /// <summary>
    /// Convert mmol/L to mg/dL
    /// </summary>
    /// <param name="mmol">Glucose value in mmol/L</param>
    /// <returns>Glucose value in mg/dL</returns>
    [HttpGet("convert/mmol-to-mgdl/{mmol:double}")]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<double> MmolToMGDL(double mmol)
    {
        var result = _statisticsService.MmolToMGDL(mmol);
        return Ok(result);
    }

    /// <summary>
    /// Validate treatment data for completeness and consistency
    /// </summary>
    /// <param name="treatment">Treatment to validate</param>
    /// <returns>True if treatment data is valid</returns>
    [HttpPost("validate/treatment")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public ActionResult<bool> ValidateTreatmentData([FromBody] Treatment treatment)
    {
        var result = _statisticsService.ValidateTreatmentData(treatment);
        return Ok(result);
    }

    /// <summary>
    /// Clean and filter treatment data
    /// </summary>
    /// <param name="treatments">Array of treatments to clean</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Cleaned collection of treatments</returns>
    [HttpPost("clean/treatments")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<IEnumerable<Treatment>>> CleanTreatmentData(
        [FromBody] Treatment[] treatments,
        CancellationToken cancellationToken = default
    )
    {
        if (await this.ValidateEachAsync(treatments, "Treatment", cancellationToken) is { } rejected)
            return rejected;

        var result = _statisticsService.CleanTreatmentData(treatments);
        return Ok(result);
    }

    /// <summary>
    /// Gets comprehensive statistics for multiple time periods (1, 3, 7, 14, 30, and 90 days).
    /// Reads sensor glucose, bolus, carb, and temp-basal data for the 90-day window once and slices each period from it,
    /// computes <see cref="GlucoseAnalytics"/>, <see cref="TreatmentSummary"/>, and
    /// <see cref="InsulinDeliveryStatistics"/>, and caches the result for 5 minutes. Profile basal
    /// stands in for the time a period's pump reported nothing. GMI reliability is
    /// assessed per period against a recommended-days minimum suited to the period's length. Time in range
    /// is judged by the person's target group, which a public share never reads (it gets the default
    /// 70-180 group). Each response is narrowed to the caller's read scopes, and each period lists what
    /// that left out in `withheldParts`.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="MultiPeriodStatistics"/> containing a <see cref="PeriodStatistics"/>
    /// entry for each of the six standard periods.</returns>
    /// <remarks>
    /// Profile basal stands in for the time a period's pump reported nothing; see
    /// <see cref="InsulinDeliveryReader.DeliverAsync"/>.
    /// GMI reliability is assessed per-period using context-appropriate recommended-day minimums
    /// (e.g., 1-day periods cannot require 14 days of data).
    /// The cached value holds every category; <see cref="StatisticsReadScopeGuard"/> narrows each
    /// response to the caller's scopes.
    /// </remarks>
    [HttpGet("periods")]
    [RequireScope(Scope.GlucoseRead, Scope.ReportsRead)]
    [RemoteQuery]
    public async Task<ActionResult<MultiPeriodStatistics>> GetMultiPeriodStatistics(
        CancellationToken cancellationToken = default
    )
    {
        // Cache for 5 minutes: long enough to absorb rapid dashboard refreshes,
        // short enough that newly-imported connector data (basal StateSpans, etc.) appears promptly.
        var result = await _cache.GetOrSetAsync(
            $"{TenantCacheFamily.Statistics}:multi-period",
            () => ComputeMultiPeriodStatisticsAsync(cancellationToken),
            TimeSpan.FromMinutes(5),
            cancellationToken);

        return Ok(StatisticsReadScopeGuard.Redact(
            result, HttpContext.GetGrantedScopes(), HttpContext.IsShareAccess()));
    }

    private async Task<MultiPeriodStatistics> ComputeMultiPeriodStatisticsAsync(CancellationToken cancellationToken)
    {
        // Calculate statistics for each period
        var periods = new[] { 1, 3, 7, 14, 30, 90 };
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var result = new MultiPeriodStatistics { LastUpdated = now };

        var periodResults = new List<(int Days, PeriodStatistics Statistics)>();

        // Every window ends at `now`, so the 90-day read contains every shorter window and the repositories'
        // inclusive lower bound on Timestamp is reproduced by the slices below.
        var widestStart = now.AddDays(-periods.Max());
        var glucoseTask = RangeAnalyticsReader.ReadGlucoseAsync(_sensorGlucoseRepository, widestStart, now, cancellationToken);
        var carbTask = _carbIntakeRepository.GetAsync(from: (DateTime?)widestStart, to: (DateTime?)now, device: null, source: null, limit: int.MaxValue, descending: false, ct: cancellationToken);
        var sessionTask = _deviceEventRepository.GetAllCopiesAsync(widestStart, now, SensorSessionInference.SessionEventTypes, cancellationToken);
        var insulin = await _insulinDelivery.ReadRecordsAsync(widestStart, now, cancellationToken, glucoseTask, carbTask, sessionTask);
        var schedule = _insulinDelivery.ScheduleOver(widestStart, now);
        await InsulinDeliveryReader.FillMissingScheduledRatesAsync(insulin.TempBasals, schedule, cancellationToken);
        var allGlucose = (await glucoseTask).ToList();
        var allCarbs = (await carbTask).ToList();
        var allDeviceEvents = await sessionTask;
        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        var population = await _patientRecords.GetTargetPopulationAsync(cancellationToken);

        foreach (var days in periods)
        {
            var startDate = now.AddDays(-days);
            var endDate = now;

            var filteredBoluses = insulin.ManualBoluses.Where(b => b.Timestamp >= startDate).ToList();
            var algorithmBoluses = insulin.AlgorithmBoluses.Where(b => b.Timestamp >= startDate).ToList();
            var filteredEntries = allGlucose.Where(g => g.Timestamp >= startDate).ToList();
            var filteredCarbs = allCarbs.Where(c => c.Timestamp >= startDate).ToList();

            var (basal, recorded) = await _insulinDelivery.DeliverTotalAsync(
                new InsulinDeliveryRecords(insulin with { ManualBoluses = filteredBoluses, AlgorithmBoluses = algorithmBoluses }, filteredCarbs),
                startDate,
                endDate,
                schedule,
                cancellationToken);

            var statistics = _statisticsService.CalculatePeriodStatistics(
                days,
                startDate,
                endDate,
                filteredEntries,
                filteredBoluses,
                algorithmBoluses,
                basal.TempBasals,
                basal.Suspensions,
                basal.InjectionsGiven,
                filteredCarbs,
                allDeviceEvents.Where(e => e.Timestamp >= startDate).ToList(),
                population,
                UntilMills(endDate),
                clock.Zone);
            if (!recorded)
                statistics.InsulinDelivery = null;
            else if (statistics.InsulinDelivery is { } delivery)
                InsulinDeliveryReader.Annotate(delivery, basal);
            periodResults.Add((days, statistics));
        }

        // Map results to the response object
        foreach (var periodResult in periodResults)
        {
            if (periodResult.Statistics.Analytics is { } analytics)
                clock.Annotate(analytics);

            switch (periodResult.Days)
            {
                case 1:
                    result.LastDay = periodResult.Statistics;
                    break;
                case 3:
                    result.Last3Days = periodResult.Statistics;
                    break;
                case 7:
                    result.LastWeek = periodResult.Statistics;
                    break;
                case 14:
                    result.Last14Days = periodResult.Statistics;
                    break;
                case 30:
                    result.LastMonth = periodResult.Statistics;
                    break;
                case 90:
                    result.Last90Days = periodResult.Statistics;
                    break;
            }
        }

        return result;
    }

    /// <summary>
    /// Analyze glucose patterns around site changes to identify impact of site age on control
    /// </summary>
    /// <param name="request">Request containing sensor glucose readings, device events, and analysis parameters</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Site change impact analysis with averaged glucose patterns</returns>
    [HttpPost("site-change-impact")]
    [EnableRateLimiting(ServiceRegistrationExtensions.StatisticsComputeRateLimitPolicy)]
    [RequireScope(Scope.ReportsRead)]
    public async Task<ActionResult<SiteChangeImpactAnalysis>> CalculateSiteChangeImpact(
        [FromBody] SiteChangeImpactRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var result = _statisticsService.CalculateSiteChangeImpact(
            await CountedAsync(request.Entries, cancellationToken),
            request.DeviceEvents,
            request.HoursBeforeChange,
            request.HoursAfterChange,
            request.BucketSizeMinutes
        );
        return Ok(result);
    }

    /// <summary>
    /// How glucose runs in the hours around each pump site change of a date range, from the
    /// canonical stream's readings. A caller without <c>devices.read</c> is served no site change
    /// (<see cref="StatisticsReadScopeGuard"/>).
    /// </summary>
    /// <param name="startDate">Start of the window (inclusive, UTC).</param>
    /// <param name="endDate">End of the window (UTC).</param>
    /// <param name="hoursBeforeChange">Hours before each site change to analyze.</param>
    /// <param name="hoursAfterChange">Hours after each site change to analyze.</param>
    /// <param name="bucketSizeMinutes">Time bucket size in minutes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The analysis, with <c>hasSufficientData</c> false when the window holds too few site changes or readings</returns>
    [HttpGet("site-change-impact")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    public async Task<ActionResult<SiteChangeImpactAnalysis>> GetSiteChangeImpact(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery, Range(SiteChangeImpactRequest.MinHours, SiteChangeImpactRequest.MaxHours)] int hoursBeforeChange = 12,
        [FromQuery, Range(SiteChangeImpactRequest.MinHours, SiteChangeImpactRequest.MaxHours)] int hoursAfterChange = 24,
        [FromQuery, Range(SiteChangeImpactRequest.MinBucketSizeMinutes, SiteChangeImpactRequest.MaxBucketSizeMinutes)] int bucketSizeMinutes = 30,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectDateSpan(startDate, endDate) is { } overlong)
            return overlong;

        var (startUtc, endUtc) = (startDate.AsUtc(), endDate.AsUtc());
        var glucoseTask = RangeAnalyticsReader.ReadGlucoseAsync(_sensorGlucoseRepository, startUtc, endUtc, cancellationToken);
        var eventsTask = StatisticsReadScopeGuard.AllowsDevices(HttpContext.GetGrantedScopes())
            ? _deviceEventRepository.GetAsync(startUtc, endUtc, null, null, int.MaxValue, 0, descending: false, cancellationToken)
            : Task.FromResult<IEnumerable<DeviceEvent>>([]);
        await Task.WhenAll(glucoseTask, eventsTask);

        return Ok(_statisticsService.CalculateSiteChangeImpact(
            await glucoseTask, await eventsTask, hoursBeforeChange, hoursAfterChange, bucketSizeMinutes));
    }

    /// <summary>
    /// Calculate daily basal/bolus ratio statistics for a date range, with each day's carbs. The profile's
    /// schedule stands in for the time a pump reported nothing (<see cref="InsulinDeliveryReader.DeliverAsync"/>).
    /// </summary>
    /// <returns>Daily basal/bolus ratio breakdown and carb totals, with averages; no days and the reason when the tenant has no timezone</returns>
    [HttpGet("daily-basal-bolus-ratios")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    public async Task<ActionResult<DailyBasalBolusRatioResponse>> GetDailyBasalBolusRatios(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var (rejected, window) = await this.ResolveAnalyticsWindowAsync(startDate, endDate, _tenantClock, cancellationToken);
        if (rejected is not null)
            return rejected;
        if (window.Clock.Zone is not { } tz)
            return Ok(new DailyBasalBolusRatioResponse { TimeZoneUnavailableReason = window.Clock.Reason });

        var (startDt, endDt) = (window.StartUtc, window.EndUtc);

        var records = await _insulinDelivery.ReadDeliveryRecordsAsync(startDt, endDt, cancellationToken);
        var insulin = records.Insulin;
        var (basal, _) = await _insulinDelivery.DeliverTotalAsync(
            records, startDt, endDt, _insulinDelivery.ScheduleOver(startDt, endDt), cancellationToken);
        var result = _statisticsService.CalculateDailyBasalBolusRatios(
            insulin.ManualBoluses,
            insulin.AlgorithmBoluses,
            basal.TempBasals,
            basal.Suspensions,
            startDt,
            UntilMills(endDt),
            tz,
            basal.InjectionsGiven,
            records.Carbs
        );
        result.IsBasalEstimated = basal.IsEstimated;
        result.BasalScheduleMissingHours = basal.ScheduleMissingHours;
        result.BasalScheduleWithheldHours = basal.ScheduleWithheldHours;
        if (basal.ScheduleWithheldHours > 0)
        {
            result.AverageBasalPercent = result.AverageBolusPercent = null;
            foreach (var day in result.DailyData)
                day.BasalPercent = day.BolusPercent = null;
        }
        // A clamped caller is served part of yesterday, and nothing in the records says so.
        if (!HttpContext.IsCallerHistoryClamped())
            CompleteDayDose.AddTo(result, insulin, basal, startDt, _timeProvider.GetUtcNow(), tz);
        result.DailyData.RemoveAll(row =>
        {
            var day = DateOnly.ParseExact(row.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            return !InsulinDeliveryReader.RecordedWithin(
                records, basal, LocalSlotBinning.DayStartMills(day, tz), LocalSlotBinning.DayStartMills(day.AddDays(1), tz));
        });
        return Ok(result);
    }

    /// <summary>
    /// The time in [<paramref name="startDate"/>, <paramref name="endDate"/>), up to now, that statistics leave out,
    /// so a report can say how much of its period its figures do not use.
    /// </summary>
    /// <param name="startDate">Start of the period (inclusive, UTC).</param>
    /// <param name="endDate">End of the period (exclusive, UTC).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("excluded-time")]
    [RequireScope(Scope.GlucoseRead)]
    [RemoteQuery]
    public async Task<ActionResult<ExcludedTimeSummary>> GetExcludedTime(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectDateSpan(startDate, endDate) is { } overlong)
            return overlong;

        return Ok(await DataExclusionTime.SummariseAsync(
            _stateSpanRepository, startDate.ToMills(), UntilMills(endDate), cancellationToken));
    }

    /// <summary>
    /// Pre-aggregated month-by-day statistics for the calendar punch-card view. Fetches glucose,
    /// boluses, carb intakes, and basal records in a single batch for
    /// <see cref="IStatisticsService.CalculatePunchCard"/> (no per-day round-trips). Without either
    /// <c>reports.read</c> or <c>treatments.read</c>, every carb, insulin and ratio figure is null. What the
    /// caller's access left out is listed in `withheldParts`.
    /// </summary>
    /// <param name="startDate">Inclusive start calendar date in the tenant's timezone.</param>
    /// <param name="endDate">Inclusive end calendar date in the tenant's timezone.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see cref="PunchCardResponse"/> with months, days, and global maxes for chart scaling.</returns>
    /// <remarks>
    /// The insulin and carbs of a caller that may not see them are never read
    /// (<see cref="StatisticsReadScopeGuard.WithheldFromPunchCard"/>).
    /// </remarks>
    [HttpGet("punch-card")]
    [RequireScope(Scope.GlucoseRead, Scope.ReportsRead)]
    [RemoteQuery]
    public async Task<ActionResult<PunchCardResponse>> GetPunchCardData(
        [FromQuery] DateOnly startDate,
        [FromQuery] DateOnly endDate,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectDateSpan(startDate.ToDateTime(TimeOnly.MinValue), endDate.ToDateTime(TimeOnly.MinValue)) is { } overlong)
            return overlong;

        var granted = HttpContext.GetGrantedScopes();
        var withheld = StatisticsReadScopeGuard.WithheldFromPunchCard(granted, HttpContext.IsShareAccess());
        var clock = await _tenantClock.ResolveAsync(cancellationToken);
        if (clock.Zone is not { } tz)
            return Ok(new PunchCardResponse { TimeZoneUnavailableReason = clock.Reason, WithheldParts = withheld });

        var card = (await _punchCard.ReadAsync(
            startDate, endDate, tz,
            treatments: !withheld.Contains(StatisticsPart.Treatments),
            schedule: true,
            excludedDays: AnalyticsReadScopes.Allows(granted, Scope.GlucoseRead),
            cancellationToken)).Card;
        card.WithheldParts = withheld;
        return Ok(card);
    }

    /// <summary>
    /// Calculate comprehensive insulin delivery statistics for a date range
    /// </summary>
    /// <param name="startDate">Start of the period.</param>
    /// <param name="endDate">End of the period.</param>
    /// <param name="includeBoluses">Fill <see cref="InsulinDeliveryStatistics.ManualBoluses"/> with the records behind <see cref="InsulinDeliveryStatistics.ManualBolus"/>; ignored unless the caller holds treatments.read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Comprehensive insulin delivery statistics</returns>
    [HttpGet("insulin-delivery-stats")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    public async Task<ActionResult<InsulinDeliveryStatistics>> GetInsulinDeliveryStatistics(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] bool includeBoluses = false,
        CancellationToken cancellationToken = default
    )
    {
        if (this.RejectDateSpan(startDate, endDate) is { } overlong)
            return overlong;

        var (result, boluses) = await _insulinDelivery.ReadAsync(startDate, endDate, cancellationToken);
        if (includeBoluses && AnalyticsReadScopes.Allows(HttpContext.GetGrantedScopes(), Scope.TreatmentsRead))
            result.ManualBoluses = StatisticsService.CountedBoluses(boluses).ToList();
        return Ok(result);
    }

    /// <summary>
    /// Calculate comprehensive basal analysis statistics for a date range. Basal injections count as
    /// scheduled basal (<see cref="StatisticsService.BasalInjectionPieces"/>), and the profile's schedule
    /// stands in only for the time a pump reported nothing (<see cref="InsulinDeliveryReader.DeliverAsync"/>).
    /// </summary>
    /// <param name="startDate">Start date of the analysis period</param>
    /// <param name="endDate">End date of the analysis period</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Comprehensive basal analysis with stats, temp basal info, and hourly percentiles</returns>
    [HttpGet("basal-analysis")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    public async Task<ActionResult<BasalAnalysisResponse>> GetBasalAnalysis(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var (rejected, window) = await this.ResolveAnalyticsWindowAsync(startDate, endDate, _tenantClock, cancellationToken);
        if (rejected is not null)
            return rejected;

        var (startUtc, endUtc, clock) = window;

        var records = await _insulinDelivery.ReadDeliveryRecordsAsync(startUtc, endUtc, cancellationToken);
        var schedule = _insulinDelivery.ScheduleOver(startUtc, endUtc);
        await InsulinDeliveryReader.FillMissingScheduledRatesAsync(records.Insulin.TempBasals, schedule, cancellationToken);
        var (basal, _) = await _insulinDelivery.DeliverTotalAsync(records, startUtc, endUtc, schedule, cancellationToken);

        var result = _statisticsService.CalculateBasalAnalysis(
            basal.TempBasals,
            basal.Suspensions,
            startUtc,
            endUtc,
            UntilMills(endUtc),
            clock.Zone,
            basal.InjectionsReaching,
            extendedBolusIsBasal: HttpContext.IsShareAccess()
        );
        result.TimeZoneUnavailableReason = clock.Reason;
        result.IsBasalEstimated = basal.IsEstimated;
        result.BasalScheduleMissingHours = basal.ScheduleMissingHours;
        result.BasalScheduleWithheldHours = basal.ScheduleWithheldHours;
        return Ok(result);
    }

    /// <summary>
    /// Calculates the average insulin delivered per hour of day, split by scheduled
    /// basal, temp adjustments, and boluses, as <see cref="IStatisticsService.CalculateHourlyInsulinDelivery"/>
    /// describes. Basal injections are read from <see cref="StatisticsService.BasalInjectionReadSpan"/>,
    /// and the profile's schedule stands in for the time a pump reported nothing, on a closed loop only from
    /// the loop's first record (<see cref="InsulinDeliveryReader.DeliverAsync"/>). Basal insulin is
    /// duration-weighted across the user-local hours each TempBasal overlaps, and averages are taken over
    /// the days that have delivery data, so the days before a closed loop's first record do not dilute
    /// them. Also serves the profile's scheduled rate per hour and the period totals of total and basal
    /// delivery.
    /// </summary>
    /// <param name="startDate">Start date of the analysis period (UTC)</param>
    /// <param name="endDate">End date of the analysis period (UTC)</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>24 hourly averages, the period totals and the number of days with data; none of them and the reason when the tenant has no timezone</returns>
    [HttpGet("hourly-insulin-delivery")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    public async Task<ActionResult<HourlyInsulinDeliveryResponse>> GetHourlyInsulinDelivery(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var (rejected, window) = await this.ResolveAnalyticsWindowAsync(startDate, endDate, _tenantClock, cancellationToken);
        if (rejected is not null)
            return rejected;

        var (startUtc, endUtc, clock) = window;
        if (clock.Zone is not { } userTz)
            return Ok(new HourlyInsulinDeliveryResponse
            {
                StartDate = startUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EndDate = endUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TimeZoneUnavailableReason = clock.Reason,
            });

        var profileSegmentsTask = _insulinDelivery.ReadProfileBasalSegmentsAsync(startUtc, endUtc, cancellationToken);
        var recordsTask = _insulinDelivery.ReadDeliveryRecordsAsync(startUtc, endUtc, cancellationToken);
        await Task.WhenAll(profileSegmentsTask, recordsTask);

        var records = await recordsTask;
        var insulin = records.Insulin;
        var profileSegments = await profileSegmentsTask;
        var schedule = _insulinDelivery.ScheduleFrom(async ct => new ProfileBasalSchedule(
            profileSegments,
            await ScheduledBasal.OverridesAsync(_stateSpanRepository, startUtc.ToMills(), endUtc.ToMills(), ct)));
        var (basal, _) = await _insulinDelivery.DeliverTotalAsync(records, startUtc, endUtc, schedule, cancellationToken);

        var result = _statisticsService.CalculateHourlyInsulinDelivery(
            basal.TempBasals,
            basal.Suspensions,
            insulin.ManualBoluses,
            insulin.AlgorithmBoluses,
            startUtc,
            endUtc,
            UntilMills(endUtc),
            userTz,
            basal.InjectionsReaching,
            profileSegments
        );
        result.IsBasalEstimated = basal.IsEstimated;
        result.BasalScheduleMissingHours = basal.ScheduleMissingHours;
        result.BasalScheduleWithheldHours = basal.ScheduleWithheldHours;
        if (basal.ScheduleWithheldHours > 0)
        {
            foreach (var periods in new[] { result.TotalDeliveryPeriods, result.BasalPeriods })
                periods.Morning.Percent = periods.Afternoon.Percent = periods.EveningNight.Percent = null;
        }
        return Ok(ReportRecordsReadScopeGuard.Redact(result, HttpContext.GetGrantedScopes()));
    }

    /// <summary>
    /// Calculates AID (Automated Insulin Delivery) system metrics for a date range.
    /// Uses patient device records to segment the period by algorithm and compute time-weighted metrics
    /// via <see cref="AidSystemMetricsReader"/>. CGM active time is measured against the registered
    /// CGMs' windows where any are registered. The target range is optional; the report goes without
    /// it if it cannot be read. Each figure is narrowed to the caller's categories. A history-clamped
    /// caller reads the last 24 hours whatever the dates, and a window ending in the future stops at now.
    /// </summary>
    /// <param name="startDate">Inclusive start of the analysis period (UTC).</param>
    /// <param name="endDate">Inclusive end of the analysis period (UTC).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An <see cref="AidSystemMetrics"/> object containing loop-on time, site-change counts,
    /// CGM active percent, and per-algorithm segment breakdowns.</returns>
    /// <remarks>
    /// CGM active time comes from <see cref="IStatisticsService.CalculateCgmActivePercent"/>,
    /// measured against the registered CGMs' windows where the tenant has registered any. The target
    /// range is optional; the report goes without it if it cannot be read. Each figure is narrowed to
    /// the caller's categories by <see cref="AidSystemMetricsReadScopeGuard"/>. A window ending in
    /// the future stops at now. A history-clamped caller reads the part of the window inside its last
    /// <see cref="HistoryClamp.WindowHours"/> hours (<see cref="LoopAnalysisRanges.Intersect"/>); a
    /// window that ends before them reads nothing and is flagged
    /// <see cref="AidSystemMetrics.RangeOutsideHistory"/>.
    /// </remarks>
    [HttpGet("aid-system-metrics")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    public async Task<ActionResult<AidSystemMetrics>> GetAidSystemMetrics(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var startDt = DateTime.SpecifyKind(startDate, DateTimeKind.Utc);
        var endDt = DateTime.SpecifyKind(endDate, DateTimeKind.Utc);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var clamped = HttpContext.IsCallerHistoryClamped();
        if (!clamped && this.RejectDateSpan(startDt, endDt) is { } overlong)
            return overlong;
        endDt = TimeBounds.Earlier(now, endDt);
        if (clamped)
        {
            var windowStart = now - HistoryClamp.Window;
            var cut = LoopAnalysisRanges.Intersect(
                new LoopAnalysisResolvedRange { From = startDt, To = endDt }, windowStart, now, TimeZoneInfo.Utc);
            if (cut.To <= cut.From)
                return Ok(new AidSystemMetrics { RangeOutsideHistory = endDt <= windowStart });
            (startDt, endDt) = (cut.From, cut.To);
        }

        return Ok(AidSystemMetricsReadScopeGuard.Redact(
            await _aidSystemMetrics.ReadAsync(startDt, endDt, cancellationToken),
            HttpContext.GetGrantedScopes()));
    }
}

/// <summary>
/// Request model for glycemic variability calculation
/// </summary>
public class GlycemicVariabilityRequest
{
    /// <summary>
    /// Collection of glucose values in mg/dL
    /// </summary>
    public IEnumerable<double> Values { get; set; } = Enumerable.Empty<double>();

    /// <summary>
    /// Collection of sensor glucose readings with timestamps
    /// </summary>
    public IEnumerable<SensorGlucose> Entries { get; set; } = Enumerable.Empty<SensorGlucose>();
}

/// <summary>
/// Request model for time in range calculation
/// </summary>
public class TimeInRangeRequest
{
    /// <summary>
    /// Collection of sensor glucose readings
    /// </summary>
    public IEnumerable<SensorGlucose> Entries { get; set; } = Enumerable.Empty<SensorGlucose>();
}

/// <summary>
/// Request model for glucose distribution calculation
/// </summary>
public class GlucoseDistributionRequest
{
    /// <summary>
    /// Collection of sensor glucose readings
    /// </summary>
    public IEnumerable<SensorGlucose> Entries { get; set; } = Enumerable.Empty<SensorGlucose>();

    /// <summary>
    /// Optional distribution bins
    /// </summary>
    public IEnumerable<DistributionBin>? Bins { get; set; }
}

/// <summary>
/// Request model for comprehensive glucose analytics
/// </summary>
public class GlucoseAnalyticsRequest
{
    /// <summary>
    /// Collection of sensor glucose readings
    /// </summary>
    public IEnumerable<SensorGlucose> Entries { get; set; } = Enumerable.Empty<SensorGlucose>();

    /// <summary>
    /// Optional collection of bolus deliveries
    /// </summary>
    public IEnumerable<Bolus>? Boluses { get; set; }

    /// <summary>
    /// Optional collection of carb intakes
    /// </summary>
    public IEnumerable<CarbIntake>? CarbIntakes { get; set; }
}

/// <summary>
/// Request model for extended glucose analytics with GMI, GRI, and clinical assessment
/// </summary>
public class ExtendedGlucoseAnalyticsRequest
{
    /// <summary>
    /// Collection of sensor glucose readings
    /// </summary>
    public IEnumerable<SensorGlucose> Entries { get; set; } = Enumerable.Empty<SensorGlucose>();

    /// <summary>
    /// Optional collection of bolus deliveries
    /// </summary>
    public IEnumerable<Bolus>? Boluses { get; set; }

    /// <summary>
    /// Optional collection of carb intakes
    /// </summary>
    public IEnumerable<CarbIntake>? CarbIntakes { get; set; }

    /// <summary>
    /// Diabetes population type for clinical target assessment; the person's target group when null
    /// </summary>
    [EnumDataType(typeof(DiabetesPopulation))]
    public DiabetesPopulation? Population { get; set; }

    /// <summary>
    /// Start of the window the readings were requested for. With <see cref="EndDate"/> it sets the reliability minimum,
    /// and the time the sensor was worn is measured over it. Without it, from the first reading.
    /// </summary>
    public DateTime? StartDate { get; set; }

    /// <summary>
    /// End of the window the readings were requested for. Without it, to the last reading.
    /// </summary>
    public DateTime? EndDate { get; set; }
}

/// <summary>
/// Request model for treatment summary calculation
/// </summary>
public class TreatmentSummaryRequest
{
    /// <summary>
    /// Optional collection of bolus deliveries
    /// </summary>
    public IEnumerable<Bolus>? Boluses { get; set; }

    /// <summary>
    /// Optional collection of carb intakes
    /// </summary>
    public IEnumerable<CarbIntake>? CarbIntakes { get; set; }

    /// <summary>
    /// Calendar days the records cover, for the per-day averages. Defaults to one day.
    /// </summary>
    public int? DayCount { get; set; }
}

/// <summary>
/// Request model for clinical assessment
/// </summary>
public class ClinicalAssessmentRequest
{
    /// <summary>
    /// Glucose analytics to assess
    /// </summary>
    public GlucoseAnalytics Analytics { get; set; } = new();
}

/// <summary>
/// Request model for data sufficiency assessment
/// </summary>
public class DataSufficiencyRequest
{
    public const int MinDays = 1;
    public const int MaxDays = 365;
    public const int MinExpectedReadingsPerDay = 1;
    public const int MaxExpectedReadingsPerDay = 24 * 60;

    /// <summary>
    /// Collection of sensor glucose readings
    /// </summary>
    public IEnumerable<SensorGlucose> Entries { get; set; } = Enumerable.Empty<SensorGlucose>();

    /// <summary>
    /// Number of days to assess (default: 14)
    /// </summary>
    [Range(MinDays, MaxDays)]
    public int Days { get; set; } = 14;

    /// <summary>
    /// Expected readings per day based on sensor type (default: 288 for 5-minute intervals)
    /// </summary>
    [Range(MinExpectedReadingsPerDay, MaxExpectedReadingsPerDay)]
    public int ExpectedReadingsPerDay { get; set; } = 288;
}

/// <summary>
/// Request model for site change impact analysis
/// </summary>
public class SiteChangeImpactRequest
{
    public const int MinHours = 1;
    public const int MaxHours = 7 * 24;
    public const int MinBucketSizeMinutes = 5;
    public const int MaxBucketSizeMinutes = 240;

    /// <summary>
    /// Collection of sensor glucose readings
    /// </summary>
    public IEnumerable<SensorGlucose> Entries { get; set; } = Enumerable.Empty<SensorGlucose>();

    /// <summary>
    /// Collection of device events (must include site changes)
    /// </summary>
    public IEnumerable<DeviceEvent> DeviceEvents { get; set; } = Enumerable.Empty<DeviceEvent>();

    /// <summary>
    /// Hours before site change to analyze (default: 12)
    /// </summary>
    [Range(MinHours, MaxHours)]
    public int HoursBeforeChange { get; set; } = 12;

    /// <summary>
    /// Hours after site change to analyze (default: 24)
    /// </summary>
    [Range(MinHours, MaxHours)]
    public int HoursAfterChange { get; set; } = 24;

    /// <summary>
    /// Time bucket size for averaging in minutes (default: 30)
    /// </summary>
    [Range(MinBucketSizeMinutes, MaxBucketSizeMinutes)]
    public int BucketSizeMinutes { get; set; } = 30;
}
