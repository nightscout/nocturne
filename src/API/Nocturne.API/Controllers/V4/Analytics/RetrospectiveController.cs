using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Constants;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
namespace Nocturne.API.Controllers.V4.Analytics;
/// <summary>
/// Day-in-review data: IOB, COB, interpolated glucose and basal rate at a point in time, or across
/// a day as a timeline.
/// </summary>
/// <remarks>
/// Three endpoints are exposed:
/// <list type="bullet">
///   <item><term>GET /at</term><description>Single point-in-time snapshot with IOB, COB, glucose, basal, and recent treatments.</description></item>
///   <item><term>GET /timeline</term><description>Full-day timeline sampled at a configurable interval (1-60 minutes).</description></item>
///   <item><term>GET /basal-timeline</term><description>Basal rate timeline showing scheduled vs. temp rates throughout a day.</description></item>
/// </list>
/// Glucose values are linearly interpolated from surrounding <see cref="Entry"/> records.
/// The point reads IOB and COB through <see cref="IIobCobReader"/>, the timeline through <see cref="IIobCobSeriesReader"/>.
/// The basal is the temp basal in force, else the scheduled rate; with neither there is no basal.
/// </remarks>
/// <seealso cref="IIobCalculator"/>
/// <seealso cref="ICobCalculator"/>
/// <seealso cref="IEntryService"/>
/// <seealso cref="IBasalRateResolver"/>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/[controller]")]
[Produces("application/json")]
public class RetrospectiveController : ControllerBase
{
    private readonly IEntryService _entryService;
    private readonly ITempBasalRepository _tempBasalRepository;
    private readonly IBolusRepository _bolusRepository;
    private readonly IPumpSnapshotRepository _pumpSnapshotRepository;
    private readonly IBasalSegmentService _basalSegments;
    private readonly IExtendedBolusSchedule _extendedBolusSchedule;
    private readonly IStateSpanRepository _stateSpanRepository;
    private readonly IIobCobReader _iobCobReader;
    private readonly IIobCobSeriesReader _iobCobSeriesReader;
    private readonly ICategoryReadContext _readContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RetrospectiveController> _logger;
    public RetrospectiveController(
        IEntryService entryService,
        ITempBasalRepository tempBasalRepository,
        IBolusRepository bolusRepository,
        IPumpSnapshotRepository pumpSnapshotRepository,
        IBasalSegmentService basalSegments,
        IExtendedBolusSchedule extendedBolusSchedule,
        IStateSpanRepository stateSpanRepository,
        IIobCobReader iobCobReader,
        IIobCobSeriesReader iobCobSeriesReader,
        ICategoryReadContext readContext,
        TimeProvider timeProvider,
        ILogger<RetrospectiveController> logger
    )
    {
        _entryService = entryService;
        _tempBasalRepository = tempBasalRepository;
        _bolusRepository = bolusRepository;
        _pumpSnapshotRepository = pumpSnapshotRepository;
        _basalSegments = basalSegments;
        _extendedBolusSchedule = extendedBolusSchedule;
        _stateSpanRepository = stateSpanRepository;
        _iobCobReader = iobCobReader;
        _iobCobSeriesReader = iobCobSeriesReader;
        _readContext = readContext;
        _timeProvider = timeProvider;
        _logger = logger;
    }
    /// <summary>
    /// Get retrospective data at a specific point in time
    /// Returns IOB, COB, glucose, basal rate, and recent treatments
    /// </summary>
    /// <param name="time">Unix timestamp in milliseconds for the retrospective point</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Retrospective data at the specified time</returns>
    /// <response code="200">Returns the retrospective data</response>
    /// <response code="400">If the time parameter is invalid</response>
    /// <response code="500">If there was an internal server error</response>
    [HttpGet("at")]
    [RemoteQuery]
    [RequireScope(Scope.GlucoseRead, Scope.TreatmentsRead)]
    [ProducesResponseType(typeof(RetrospectiveDataResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<RetrospectiveDataResponse>> GetRetrospectiveData(
        [FromQuery] long time,
        CancellationToken cancellationToken = default
    )
    {
        if (time <= 0)
        {
            return this.BadRequestProblem("Time parameter must be a positive Unix timestamp in milliseconds");
        }
        // Get glucose entries for context (entries around the target time)
        // Use JSON format for the findQuery with mills field
        var fromMills = time - (30 * 60 * 1000); // 30 minutes before
        var toMills = time + (5 * 60 * 1000);    // 5 minutes after
        var findQuery = $"{{\"mills\":{{\"$gte\":{fromMills},\"$lte\":{toMills}}}}}";
        var entries = await _entryService.QueryEntriesAsync(
            new EntryQuery { Type = "sgv", Count = 50, Find = findQuery },
            cancellationToken
        );
        var entryList = entries?.ToList() ?? new List<Entry>();
        _logger.LogDebug("GetRetrospectiveData: Found {Count} entries for time {Time} (range: {From} to {To})",
            entryList.Count, time, fromMills, toMills);
        var reading = await _iobCobReader.ReadTotalAsync(time, live: false, cancellationToken);
        var iobResult = reading.Iob;
        var cobResult = reading.Cob;
        var (boluses, tempBasals, carbIntakes, suspensions) = reading.Inputs;
        // Get glucose at the specified time (interpolated)
        var glucoseData = GetGlucoseAtTime(entryList, time);
        // Get basal rate at the specified time
        var scheduledAtTime = await ScheduledBasalAsync(time, time + 1, cancellationToken);
        var basalData = GetBasalRateAtTime(
            StatisticsService.ClipOverlappingTempBasals(
                tempBasals, suspensions, Math.Min(time + 1, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds())),
            time,
            scheduledAtTime.At,
            BasalReadableFrom());
        // Get recent treatments as summary data (boluses and carb intakes within 30 minutes)
        var recentTreatments = new List<TreatmentSummaryData>();
        var recentCutoff = time - 30 * 60 * 1000;
        foreach (var b in boluses.Where(b => b.Mills >= recentCutoff && b.Mills <= time).OrderByDescending(b => b.Mills).Take(10))
        {
            recentTreatments.Add(new TreatmentSummaryData
            {
                Id = b.Id.ToString(),
                Mills = b.Mills,
                EventType = TreatmentTypes.Bolus,
                Insulin = b.Insulin,
            });
        }
        foreach (var c in carbIntakes.Where(c => c.Mills >= recentCutoff && c.Mills <= time).OrderByDescending(c => c.Mills).Take(10))
        {
            recentTreatments.Add(new TreatmentSummaryData
            {
                Id = c.Id.ToString(),
                Mills = c.Mills,
                EventType = TreatmentTypes.CarbCorrection,
                Carbs = c.Carbs,
            });
        }
        recentTreatments = recentTreatments.OrderByDescending(t => t.Mills).Take(10).ToList();
        var response = new RetrospectiveDataResponse
        {
            Time = time,
            TimeFormatted = DateTimeOffset.FromUnixTimeMilliseconds(time).ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Glucose = glucoseData,
            IobMissingSettings = reading.IobMissingSettings,
            CobMissingSettings = reading.CobMissingSettings,
            Iob = new IobData
            {
                Total = iobResult.Iob,
                Bolus = iobResult.BolusIob,
                Basal = iobResult.BasalIob,
                Activity = iobResult.Activity,
                ExtendedBolusCountedWhole = iobResult.ExtendedBolusCountedWhole,
                Source = iobResult.Source
            },
            Cob = cobResult is null ? null : new CobData
            {
                Total = cobResult.Cob,
                IsDecaying = cobResult.IsDecaying ?? 0,
                CarbsHr = cobResult.CarbsHr,
                RawCarbImpact = cobResult.RawCarbImpact,
                Source = cobResult.Source
            },
            Basal = basalData,
            RecentTreatments = recentTreatments
        };
        return Ok(RetrospectiveReadScopeGuard.Redact(response, HttpContext.GetGrantedScopes()));
    }
    /// <summary>
    /// Get retrospective data for an entire day at specified interval
    /// Returns IOB, COB, glucose, and basal data for every interval throughout the day
    /// </summary>
    /// <param name="date">Date in YYYY-MM-DD format</param>
    /// <param name="intervalMinutes">Interval in minutes between data points (default: 5)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Array of retrospective data points for the entire day</returns>
    /// <response code="200">Returns the retrospective timeline data</response>
    /// <response code="400">If parameters are invalid</response>
    /// <response code="500">If there was an internal server error</response>
    [HttpGet("timeline")]
    [RequireScope(Scope.GlucoseRead, Scope.TreatmentsRead)]
    [ProducesResponseType(typeof(RetrospectiveTimelineResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<RetrospectiveTimelineResponse>> GetRetrospectiveTimeline(
        [FromQuery] string date,
        [FromQuery, Range(AnalyticsIntervalBounds.MinMinutes, AnalyticsIntervalBounds.MaxMinutes)] int intervalMinutes = 5,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrEmpty(date) || !UploaderTimestamp.TryParse(date, out var parsedDate))
        {
            return this.BadRequestProblem("Date parameter must be in YYYY-MM-DD format");
        }
        // Calculate day boundaries
        var dayStart = new DateTimeOffset(parsedDate.Year, parsedDate.Month, parsedDate.Day, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1).AddMilliseconds(-1);
        var startMills = dayStart.ToUnixTimeMilliseconds();
        var endMills = dayEnd.ToUnixTimeMilliseconds();
        // Get entries for the day
        var entries = await _entryService.QueryEntriesAsync(
            new EntryQuery { Count = 5000, Find = $"find[date][$gte]={startMills}&find[date][$lte]={endMills}" },
            cancellationToken
        );
        var entryList = entries?.ToList() ?? new List<Entry>();
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var dataPoints = new List<RetrospectiveDataPoint>();
        var totalIntervals = (24 * 60) / intervalMinutes;
        var intervalMs = intervalMinutes * 60 * 1000L;
        var lastPoint = startMills + (totalIntervals - 1) * intervalMs;
        // Treatments are read to the day's end, past the last tick: a record after it can change which
        // stream StatisticsService.ClipOverlappingTempBasals ranks first, and so a tick's basal.
        var series = await _iobCobSeriesReader.ReadSeriesAsync(
            new IobCobSeriesWindow(startMills, lastPoint, intervalMs) { ReadEnd = endMills }, now, readCarbs: true, cancellationToken);
        var delivered = StatisticsService.ClipOverlappingTempBasals(series.TempBasals, series.Suspensions, Math.Min(endMills, now));
        var basalReadableFrom = BasalReadableFrom();
        foreach (var tick in series.Ticks)
        {
            var pointTime = tick.Mills;
            var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(pointTime);
            // Get glucose at this time
            var glucose = GetGlucoseAtTime(entryList, pointTime);
            // Get basal rate
            var basal = GetBasalRateAtTime(delivered, pointTime, series.Scheduled.At, basalReadableFrom);
            dataPoints.Add(new RetrospectiveDataPoint
            {
                Time = pointTime,
                Hour = timestamp.Hour,
                Minute = timestamp.Minute,
                TimeLabel = timestamp.ToString("HH:mm", CultureInfo.InvariantCulture),
                Glucose = glucose?.Value,
                GlucoseDirection = glucose?.Direction,
                OutsideSensorRange = glucose?.OutsideSensorRange,
                Iob = tick.Iob is { } iob ? ScaledRounding.Round(iob, 3) : null,
                BolusIob = tick.Iob is null ? null : ScaledRounding.Round(tick.BolusIob ?? 0, 3),
                BasalIob = tick.Iob is null ? null : ScaledRounding.Round(tick.BasalIob ?? 0, 3),
                Cob = tick.Cob is { } cob ? ScaledRounding.Round(cob, 1) : null,
                BasalRate = basal?.Rate,
                IsTemp = basal?.IsTemp ?? false
            });
        }
        var response = new RetrospectiveTimelineResponse
        {
            Date = date,
            StartTime = startMills,
            EndTime = endMills,
            IntervalMinutes = intervalMinutes,
            TotalPoints = dataPoints.Count,
            Data = dataPoints
        };
        return Ok(RetrospectiveReadScopeGuard.Redact(response, HttpContext.GetGrantedScopes()));
    }
    /// <summary>
    /// Get basal rate timeline for a day
    /// Returns basal rate data points showing scheduled and temp basal changes
    /// </summary>
    /// <param name="date">Date in YYYY-MM-DD format</param>
    /// <param name="intervalMinutes">Interval in minutes between data points (default: 5)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Basal rate timeline for the day</returns>
    [HttpGet("basal-timeline")]
    [RequireScope(Scope.TreatmentsRead)]
    [ProducesResponseType(typeof(BasalTimelineResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<BasalTimelineResponse>> GetBasalTimeline(
        [FromQuery] string date,
        [FromQuery, Range(AnalyticsIntervalBounds.MinMinutes, AnalyticsIntervalBounds.MaxMinutes)] int intervalMinutes = 5,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrEmpty(date) || !UploaderTimestamp.TryParse(date, out var parsedDate))
        {
            return this.BadRequestProblem("Date parameter must be in YYYY-MM-DD format");
        }
        // Calculate day boundaries
        var dayStart = new DateTimeOffset(parsedDate.Year, parsedDate.Month, parsedDate.Day, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1);
        var startMills = dayStart.ToUnixTimeMilliseconds();
        var endMills = dayEnd.ToUnixTimeMilliseconds();
        var fetchTo = dayEnd.UtcDateTime;
        var tempBasals = await InsulinDeliveryReader.ReadTempBasalsAsync(
            _tempBasalRepository, _bolusRepository, _extendedBolusSchedule,
            dayStart.UtcDateTime, fetchTo, cancellationToken);
        var suspensions = await StatisticsService.ReadPumpSuspensionsAsync(
            _stateSpanRepository, _tempBasalRepository, _bolusRepository, _pumpSnapshotRepository, dayStart.UtcDateTime, fetchTo, cancellationToken);
        var delivered = StatisticsService.ClipOverlappingTempBasals(
            tempBasals, suspensions, Math.Min(endMills, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds()));
        // Generate basal timeline
        var scheduled = await ScheduledBasalAsync(startMills, endMills, cancellationToken);
        var dataPoints = new List<BasalDataPoint>();
        var totalIntervals = (24 * 60) / intervalMinutes;
        var basalReadableFrom = BasalReadableFrom();
        for (int i = 0; i < totalIntervals; i++)
        {
            var pointTime = startMills + (i * intervalMinutes * 60 * 1000);
            var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(pointTime);
            var basal = GetBasalRateAtTime(delivered, pointTime, scheduled.At, basalReadableFrom);
            dataPoints.Add(new BasalDataPoint
            {
                Time = pointTime,
                Hour = timestamp.Hour,
                Minute = timestamp.Minute,
                TimeLabel = timestamp.ToString("HH:mm", CultureInfo.InvariantCulture),
                Rate = basal?.Rate,
                IsTemp = basal?.IsTemp ?? false
            });
        }
        var response = new BasalTimelineResponse
        {
            Date = date,
            StartTime = startMills,
            EndTime = endMills,
            IntervalMinutes = intervalMinutes,
            Data = dataPoints
        };
        return Ok(response);
    }
    #region Helper Methods
    /// <summary>
    /// Get interpolated glucose value at a specific time
    /// </summary>
    private GlucoseData? GetGlucoseAtTime(List<Entry> entries, long targetTime)
    {
        if (entries == null || entries.Count == 0) return null;
        // Sort entries by time
        var sortedEntries = entries
            .Where(e => e.Mills > 0 && e.GlucoseMgdl() > 0)
            .OrderBy(e => e.Mills)
            .ToList();
        if (sortedEntries.Count == 0) return null;
        // Find entries before and after target time
        Entry? before = null;
        Entry? after = null;
        foreach (var entry in sortedEntries)
        {
            if (entry.Mills <= targetTime)
            {
                before = entry;
            }
            else if (after == null && entry.Mills > targetTime)
            {
                after = entry;
                break;
            }
        }
        // If exact match or very close (within 2.5 minutes)
        if (before != null && Math.Abs(before.Mills - targetTime) < 2.5 * 60 * 1000)
        {
            return new GlucoseData
            {
                Value = (int)before.GlucoseMgdl(),
                Direction = before.Direction,
                OutsideSensorRange = SideOf(before),
                Delta = CalculateDelta(sortedEntries, before)
            };
        }
        // Interpolate between before and after
        if (before != null && after != null)
        {
            var beforeValue = (int)before.GlucoseMgdl();
            var afterValue = (int)after.GlucoseMgdl();
            var ratio = (double)(targetTime - before.Mills) / (after.Mills - before.Mills);
            // No value lies between a measurement and a stand-in, so the nearer reading stands.
            if (SideOf(before) is not null || SideOf(after) is not null)
            {
                var nearer = ratio < 0.5 ? before : after;
                return new GlucoseData
                {
                    Value = (int)nearer.GlucoseMgdl(),
                    Direction = nearer.Direction,
                    OutsideSensorRange = SideOf(nearer),
                };
            }
            var interpolated = beforeValue + (afterValue - beforeValue) * ratio;
            return new GlucoseData
            {
                Value = (int)Math.Round((double)interpolated),
                Direction = ratio < 0.5 ? before.Direction : after.Direction,
                Delta = afterValue - beforeValue
            };
        }
        // Only have data before or after
        if (before != null)
        {
            return new GlucoseData
            {
                Value = (int)before.GlucoseMgdl(),
                Direction = before.Direction,
                OutsideSensorRange = SideOf(before),
                Delta = CalculateDelta(sortedEntries, before)
            };
        }
        if (after != null)
        {
            return new GlucoseData
            {
                Value = (int)after.GlucoseMgdl(),
                Direction = after.Direction,
                OutsideSensorRange = SideOf(after),
                Delta = null
            };
        }
        return null;
    }
    private static SensorRangeSide? SideOf(Entry entry) =>
        SensorGlucoseWireFields.ParseRangeSide(entry.OutsideSensorRange);

    /// <summary>
    /// The change from the entry before; null when either is past the sensor's range, since a change from or to a
    /// stand-in is not known.
    /// </summary>
    private int? CalculateDelta(List<Entry> entries, Entry current)
    {
        var targetPrevTime = current.Mills - 5 * 60 * 1000; // 5 minutes ago
        var previous = entries
            .Where(e => e.Mills < current.Mills && Math.Abs(e.Mills - targetPrevTime) < 10 * 60 * 1000)
            .OrderByDescending(e => e.Mills)
            .FirstOrDefault();
        if (previous != null && SideOf(current) is null && SideOf(previous) is null)
        {
            var currentValue = (int)current.GlucoseMgdl();
            var previousValue = (int)previous.GlucoseMgdl();
            return currentValue - previousValue;
        }
        return null;
    }
    private async Task<ScheduledBasal> ScheduledBasalAsync(long from, long to, CancellationToken ct) =>
        await InsulinDeliveryReader.ScheduledBasalAsync(
            _stateSpanRepository, await _basalSegments.GetSegmentsAsync(from, to + 1, ct).ToListAsync(ct), from, to, ct);

    private long BasalReadableFrom() =>
        VisibleHistory.BasalReadableFrom(_readContext.HistoryVisibleFrom(_timeProvider.GetUtcNow().ToUnixTimeMilliseconds()));

    /// <summary>
    /// The temp basal in force at <paramref name="targetTime"/>, else <paramref name="scheduledRateAt"/>;
    /// null when neither gives a rate, when the rate of that temp basal is unknown, or when none is in force before
    /// <paramref name="readableFrom"/>.
    /// </summary>
    private static BasalData? GetBasalRateAtTime(
        List<TempBasal> tempBasals, long targetTime, Func<long, double?> scheduledRateAt, long readableFrom)
    {
        foreach (var tb in tempBasals.Where(tb => tb.EndMills is not null))
        {
            if (targetTime >= tb.StartMills && targetTime < tb.EndMills)
                return tb.DeliveredRate() is { } rate ? new BasalData { Rate = rate, IsTemp = true } : null;
        }
        return targetTime >= readableFrom && scheduledRateAt(targetTime) is { } scheduled
            ? new BasalData { Rate = scheduled, IsTemp = false }
            : null;
    }
    #endregion
}
#region Response Models
/// <summary>
/// Glucose data at a specific point in time
/// </summary>
public class GlucoseData
{
    public int Value { get; set; }
    public string? Direction { get; set; }
    public int? Delta { get; set; }

    /// <inheritdoc cref="SensorGlucose.OutsideSensorRange"/>
    public SensorRangeSide? OutsideSensorRange { get; set; }
}
/// <summary>
/// IOB data at a specific point in time
/// </summary>
public class IobData
{
    /// <summary>Null while the IOB is unknown (<see cref="IobResult.Iob"/>), and so are its parts.</summary>
    public double? Total { get; set; }

    /// <summary>The bolus part of <see cref="Total"/>; null when a device reported the total without it.</summary>
    public double? Bolus { get; set; }

    /// <summary>The net basal part of <see cref="Total"/>; null when no temp basal delivered, or a device reported the total without it.</summary>
    public double? Basal { get; set; }
    public double? Activity { get; set; }

    /// <inheritdoc cref="Nocturne.Core.Models.Widget.V4OnBoardDetail.ExtendedBolusCountedWhole"/>
    public bool ExtendedBolusCountedWhole { get; set; }
    public string? Source { get; set; }
}
/// <summary>
/// COB data at a specific point in time
/// </summary>
public class CobData
{
    public double Total { get; set; }
    public double IsDecaying { get; set; }
    public double? CarbsHr { get; set; }
    public double? RawCarbImpact { get; set; }
    public string? Source { get; set; }
}
/// <summary>
/// Basal rate data at a specific point in time
/// </summary>
public class BasalData
{
    public double Rate { get; set; }
    public bool IsTemp { get; set; }
}
/// <summary>
/// Treatment summary for recent treatments
/// </summary>
public class TreatmentSummaryData
{
    public string? Id { get; set; }
    public long Mills { get; set; }
    public string? EventType { get; set; }
    public double? Insulin { get; set; }
    public double? Carbs { get; set; }
    public double? Rate { get; set; }
    public double? Duration { get; set; }
    public string? Notes { get; set; }
}
/// <summary>
/// Response for single point retrospective data
/// </summary>
public class RetrospectiveDataResponse
{
    public long Time { get; set; }
    public string? TimeFormatted { get; set; }
    public GlucoseData? Glucose { get; set; }

    /// <summary>As <see cref="Nocturne.Core.Models.Widget.V4SummaryResponse.IobMissingSettings"/>: why <see cref="IobData.Total"/> is null.</summary>
    public IReadOnlyList<MissingTherapySetting>? IobMissingSettings { get; set; }

    /// <summary>As <see cref="Nocturne.Core.Models.Widget.V4SummaryResponse.CobMissingSettings"/>: why <see cref="Cob"/> is null.</summary>
    public IReadOnlyList<MissingTherapySetting>? CobMissingSettings { get; set; }
    public IobData? Iob { get; set; }
    public CobData? Cob { get; set; }
    public BasalData? Basal { get; set; }
    public List<TreatmentSummaryData>? RecentTreatments { get; set; }
}
/// <summary>
/// Data point for retrospective timeline
/// </summary>
public class RetrospectiveDataPoint
{
    public long Time { get; set; }
    public int Hour { get; set; }
    public int Minute { get; set; }
    public string? TimeLabel { get; set; }
    public int? Glucose { get; set; }
    public string? GlucoseDirection { get; set; }

    /// <inheritdoc cref="SensorGlucose.OutsideSensorRange"/>
    public SensorRangeSide? OutsideSensorRange { get; set; }

    /// <summary>Null while the IOB is unknown, and so are its parts.</summary>
    public double? Iob { get; set; }
    public double? BolusIob { get; set; }
    public double? BasalIob { get; set; }

    /// <summary>Null while the COB is unknown.</summary>
    public double? Cob { get; set; }

    /// <summary>The temp basal rate in force, else the scheduled rate; null when there is neither.</summary>
    public double? BasalRate { get; set; }
    public bool IsTemp { get; set; }
}
/// <summary>
/// Response for retrospective timeline
/// </summary>
public class RetrospectiveTimelineResponse
{
    public string? Date { get; set; }
    public long StartTime { get; set; }
    public long EndTime { get; set; }
    public int IntervalMinutes { get; set; }
    public int TotalPoints { get; set; }
    public List<RetrospectiveDataPoint>? Data { get; set; }
}
/// <summary>
/// Data point for basal timeline
/// </summary>
public class BasalDataPoint
{
    public long Time { get; set; }
    public int Hour { get; set; }
    public int Minute { get; set; }
    public string? TimeLabel { get; set; }

    /// <summary>As <see cref="RetrospectiveDataPoint.BasalRate"/>.</summary>
    public double? Rate { get; set; }
    public bool IsTemp { get; set; }
}
/// <summary>
/// Response for basal timeline
/// </summary>
public class BasalTimelineResponse
{
    public string? Date { get; set; }
    public long StartTime { get; set; }
    public long EndTime { get; set; }
    public int IntervalMinutes { get; set; }
    public List<BasalDataPoint>? Data { get; set; }
}
#endregion
