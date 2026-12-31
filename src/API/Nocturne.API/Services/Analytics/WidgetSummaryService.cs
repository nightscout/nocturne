using System.Text.Json;
using Nocturne.API.Reports;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Core.Contracts.Repositories;

using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Entries;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// Aggregates widget-friendly summary data from multiple sources (CGM entries, IOB, COB, treatments,
/// APS predictions, tracker state, and alarm state) for mobile widgets, watch faces, and other
/// constrained displays where response size and latency are critical.
/// </summary>
/// <seealso cref="IWidgetSummaryService"/>
public class WidgetSummaryService : IWidgetSummaryService
{
    private readonly IEntryService _entryService;
    private readonly ICanonicalGlucoseService _canonicalGlucose;
    private readonly IPrimaryCgm _primaryCgm;
    private readonly IIobCobReader _iobCobReader;
    private readonly InsulinDeliveryReader _insulinDelivery;
    private readonly CurrentBasalReader _currentBasal;
    private readonly ITrackerRepository _trackerRepository;
    private readonly IEngineAlarmRelay _alarms;
    private readonly IGlucoseStatusClassifier _statusClassifier;
    private readonly IAlertRepository _alertRepository;
    private readonly ITargetRangeResolver _targetRanges;
    private readonly ICategoryReadContext _categoryReadContext;
    private readonly TimeProvider _time;
    private readonly ILogger<WidgetSummaryService> _logger;

    /// <summary>
    /// Standard interval for CGM readings (5 minutes in milliseconds)
    /// </summary>
    private const long CgmIntervalMills = 5 * 60 * 1000;

    private const long MinuteMills = 60_000;

    /// <summary>
    /// The most readings read for an hour of history, the newest kept: twice those of a one-minute sensor, as
    /// the chart allows (<see cref="Nocturne.API.Services.ChartData.Stages.DataFetchStage"/>).
    /// </summary>
    private const int MaxReadingsPerHour = 120;

    /// <summary>How old the newest cycle may be before the tenant is read as having no loop.</summary>
    private const long LoopRecentMills = 6 * 60 * MinuteMills;

    private const long LoopEnactedMills = 15 * MinuteMills;
    private const long LoopWarnMills = LoopConstants.LateAfterMinutes * MinuteMills;
    private const long LoopUrgentMills = LoopConstants.UrgentAfterMinutes * MinuteMills;

    public WidgetSummaryService(
        IEntryService entryService,
        ICanonicalGlucoseService canonicalGlucose,
        IPrimaryCgm primaryCgm,
        IIobCobReader iobCobReader,
        InsulinDeliveryReader insulinDelivery,
        CurrentBasalReader currentBasal,
        ITrackerRepository trackerRepository,
        IEngineAlarmRelay alarms,
        IGlucoseStatusClassifier statusClassifier,
        IAlertRepository alertRepository,
        ITargetRangeResolver targetRanges,
        ICategoryReadContext categoryReadContext,
        TimeProvider timeProvider,
        ILogger<WidgetSummaryService> logger
    )
    {
        _time = timeProvider;
        _entryService = entryService;
        _canonicalGlucose = canonicalGlucose;
        _primaryCgm = primaryCgm;
        _iobCobReader = iobCobReader;
        _insulinDelivery = insulinDelivery;
        _currentBasal = currentBasal;
        _trackerRepository = trackerRepository;
        _alarms = alarms;
        _statusClassifier = statusClassifier;
        _alertRepository = alertRepository;
        _targetRanges = targetRanges;
        _categoryReadContext = categoryReadContext;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<V4SummaryResponse> GetSummaryAsync(
        int hours = 0,
        bool includePredictions = false,
        SummaryAlarmViewer? alarmViewer = null,
        bool readsTherapyProfile = false,
        CancellationToken cancellationToken = default
    )
    {
        var currentTime = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var response = new V4SummaryResponse
        {
            ServerMills = currentTime,
            AlarmKnown = false,
        };

        // Fetch data sequentially (EF Core DbContext is not thread-safe)
        var primary = await FillGlucoseAsync(response, hours, currentTime, readsTherapyProfile, cancellationToken);

        // Calculate IOB and COB using v4 types
        var onBoard = await CalculateIobCobAsync(response, cancellationToken);

        var cycleRead = _currentBasal.ReadNewestCycleAsync(currentTime, cancellationToken);
        var newestCycle = await NoneWhenFailedAsync(cycleRead);
        response.Loop = LoopStatusOf(newestCycle, currentTime);
        var estimate = new Lazy<Task<bool>>(() => ForecastEstimate.OfLoopAsync(
            _entryService, newestCycle!.Timestamp.ToMills(), _logger, cancellationToken));
        if (response.Loop is { EventualBg: not null } loop)
            loop.EventualBgIsEstimate = await estimate.Value;
        if (onBoard is not null)
        {
            response.Basal = await _currentBasal.ReadAsync(onBoard.Inputs, cycleRead, currentTime, cancellationToken);
        }

        await ReadBasalInjectionAsync(response, currentTime, cancellationToken);

        if (_categoryReadContext.IsShare)
        {
            return response;
        }

        if (primary is null)
        {
            response.PrimaryCgm = await ReadPrimaryNoticeAsync(cancellationToken);
        }

        // Process tracker statuses
        var trackerInstances = await _trackerRepository.GetActiveInstancesAsync(cancellationToken);
        response.Trackers = TrackerStatusCondenser.Condense(trackerInstances, _time.GetUtcNow().UtcDateTime);

        if (alarmViewer is not null)
        {
            await ReadAlarmAsync(response, alarmViewer, cancellationToken);
        }

        // Include predictions if requested
        if (includePredictions)
        {
            ProcessPredictions(response, newestCycle);
            if (response.Predictions is { } forecast)
                forecast.IsEstimate = await estimate.Value;
        }

        return response;
    }

    /// <inheritdoc />
    public async Task<V4GlucoseReading?> GetCurrentReadingAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (await _canonicalGlucose.GetPrimaryAsync(now.ToUtcDateTime(), cancellationToken) is { } primary)
            return MapPrimaryToGlucoseReading(primary);

        if ((await ReadGlucoseAsync(hours: 0, now, cancellationToken)).FirstOrDefault() is not { } newest || !HasValue(newest))
            return null;
        var reading = MapEntryToGlucoseReading(newest);
        reading.Delta = null;
        return reading;
    }

    /// <inheritdoc />
    public async Task<V4GlucoseReading?> GetClassifiedReadingAsync(
        bool readsTherapyProfile, CancellationToken cancellationToken = default)
    {
        var response = new V4SummaryResponse();
        await FillGlucoseAsync(
            response, hours: 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), readsTherapyProfile, cancellationToken);
        return response.Current;
    }

    /// <summary>Fills the glucose of <paramref name="response"/>, and returns the reading of the primary CGM when that is it.</summary>
    private async Task<SensorGlucose?> FillGlucoseAsync(
        V4SummaryResponse response, int hours, long currentTime, bool readsTherapyProfile, CancellationToken cancellationToken)
    {
        var primary = await _canonicalGlucose.GetPrimaryAsync(currentTime.ToUtcDateTime(), cancellationToken);
        ProcessGlucoseReadings(response, await ReadGlucoseAsync(hours, currentTime, cancellationToken), primary);
        await ClassifyCurrentReadingAsync(response, currentTime, readsTherapyProfile, cancellationToken);
        await FillCurrentDeltaAsync(response, primary, cancellationToken);
        return primary;
    }

    /// <summary>
    /// The sensor readings of the last <paramref name="hours"/>, newest first. The newest reading alone when
    /// <paramref name="hours"/> is 0 or holds none, since the current reading is served however old it is.
    /// </summary>
    private async Task<List<Entry>> ReadGlucoseAsync(int hours, long now, CancellationToken cancellationToken)
    {
        // Meter and calibration entries are not CGM readings, so they never become the current reading.
        var newest = new EntryQuery
        {
            Type = "sgv",
            Count = 1,
            ToMills = DeviceClockSkew.LatestCredible(now.ToUtcDateTime()).ToMills(),
        };
        if (hours > 0)
        {
            var window = newest with { FromMills = now - (hours * 60 * MinuteMills), Count = hours * MaxReadingsPerHour };
            var readings = (await _entryService.QueryEntriesAsync(window, cancellationToken)).ToList();
            if (readings.Count > 0)
            {
                return readings;
            }
        }

        return (await _entryService.QueryEntriesAsync(newest, cancellationToken)).ToList();
    }

    /// <summary>
    /// Sets <paramref name="primary"/>, or without one the newest of <paramref name="entries"/>, as the current reading
    /// and the entries before it as the history. A reading without a value is stored as 0 and is in neither. When it is
    /// the newest there is no current reading: a null value in one would make an installed widget drop the whole
    /// summary, and an older reading is not the current one.
    /// </summary>
    private static void ProcessGlucoseReadings(V4SummaryResponse response, List<Entry> entries, SensorGlucose? primary)
    {
        if (primary is not null)
        {
            response.Current = MapPrimaryToGlucoseReading(primary);
            response.CurrentHoldsUntilMills =
                primary.Mills + (long)CanonicalGlucoseService.PrimarySendsWithin.TotalMilliseconds;
            // A history that ran on past the current reading would draw a line back in time.
            response.History = entries
                .Where(e => e.Mills < primary.Mills && HasValue(e))
                .OrderBy(e => e.Mills)
                .Select(MapEntryToGlucoseReading)
                .ToList();
            return;
        }

        if (!entries.Any())
        {
            return;
        }

        var currentEntry = entries.First();
        response.Current = HasValue(currentEntry) ? MapEntryToGlucoseReading(currentEntry) : null;

        response.History = entries
            .Where(e => e.Id != currentEntry.Id && HasValue(e))
            .OrderBy(e => e.Mills)
            .Select(MapEntryToGlucoseReading)
            .ToList();
    }

    private static bool HasValue(Entry entry) => entry.GlucoseMgdl() > 0;

    private async Task ClassifyCurrentReadingAsync(
        V4SummaryResponse response,
        long currentTime,
        bool readsTherapyProfile,
        CancellationToken cancellationToken
    )
    {
        response.StaleAfterMills = (long)_statusClassifier.StaleAfter.TotalMilliseconds;

        if (response.Current is not { } current)
        {
            return;
        }

        // Every member classifies against the tenant's rules, as the People page does.
        try
        {
            var bounds = _categoryReadContext.IsShare
                ? _statusClassifier.Defaults
                : await _statusClassifier.ResolveThresholdsAsync(
                    await _alertRepository.GetEnabledRulesAsync(cancellationToken),
                    readsTherapyProfile ? _targetRanges : null,
                    currentTime.ToUtcDateTime(),
                    cancellationToken);
            current.Status = _statusClassifier.Classify(
                current.Sgv,
                current.Mills.ToUtcDateTime(),
                lastReadingAt: null,
                bounds,
                currentTime.ToUtcDateTime());
            var thresholds = bounds.Thresholds;
            response.Thresholds = new V4GlucoseThresholds
            {
                UrgentLow = thresholds.UrgentLow,
                Low = thresholds.Low,
                High = thresholds.High,
                UrgentHigh = thresholds.UrgentHigh,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error classifying current glucose for widget summary");
        }
    }

    /// <summary>What the primary CGM needs a person's eye for, or null (<see cref="V4SummaryResponse.PrimaryCgm"/>).</summary>
    private async Task<V4PrimaryCgmNotice?> ReadPrimaryNoticeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _primaryCgm.GetNoticeAsync(cancellationToken) is { } status
                ? new V4PrimaryCgmNotice { State = status.State, Name = status.Name }
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error reading the primary CGM for the widget summary");
            return null;
        }
    }

    private async Task FillCurrentDeltaAsync(
        V4SummaryResponse response, SensorGlucose? primary, CancellationToken cancellationToken)
    {
        if (response.Current is not { } current)
        {
            return;
        }

        current.Delta = null;
        try
        {
            var latest = primary ?? await _canonicalGlucose.GetLatestTrustedAsync(cancellationToken);
            if (latest is not null && latest.Mills == current.Mills)
            {
                current.Delta = await CurrentGlucoseChange.ForAsync(
                    latest, _canonicalGlucose, _logger, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error reading the latest glucose for the widget summary's delta");
        }
    }

    private static V4GlucoseReading MapPrimaryToGlucoseReading(SensorGlucose primary) => new()
    {
        Sgv = primary.Mgdl,
        Direction = primary.Direction?.ToDirection() ?? Direction.NONE,
        TrendRate = primary.TrendRate,
        Mills = primary.Mills,
        Noise = primary.Noise,
        OutsideSensorRange = primary.OutsideSensorRange,
    };

    /// <summary>
    /// Map an Entry to a V4GlucoseReading
    /// </summary>
    private static V4GlucoseReading MapEntryToGlucoseReading(Entry entry)
    {
        return new V4GlucoseReading
        {
            Sgv = entry.GlucoseMgdl(),
            Direction = entry.DirectionEnum,
            TrendRate = entry.TrendRate,
            Delta = entry.Delta,
            Mills = entry.Mills,
            Noise = entry.Noise,
            OutsideSensorRange = SensorGlucoseWireFields.ParseRangeSide(entry.OutsideSensorRange),
        };
    }

    /// <summary>
    /// Fills the IOB and COB of <paramref name="response"/> and returns the reading behind them; null when it failed.
    /// </summary>
    private async Task<IobCobReading?> CalculateIobCobAsync(
        V4SummaryResponse response,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();

            var reading = _categoryReadContext.IsShare
                ? await _iobCobReader.ReadDeviceTotalsAsync(now, cancellationToken)
                : await _iobCobReader.ReadFreshTotalAsync(now, cancellationToken);
            var onBoard = OnBoardFigures.Of(reading);
            response.IobKnown = onBoard.Insulin is not null;
            response.IobMissingSettings = reading.IobMissingSettings;
            response.Iob = onBoard.Insulin ?? 0;
            response.CobKnown = onBoard.Carbs is not null;
            response.Cob = onBoard.Carbs ?? 0;
            response.CobMissingSettings = reading.CobMissingSettings;

            if (response.IobKnown)
            {
                response.IobDetail = DetailOf(
                    reading.Iob.ReportedByDevice, reading.Iob.DeviceAlgorithm, reading.Iob.Device,
                    reading.Iob.DeviceHoldsUntil ?? now + DeviceReportedValues.RecencyThresholdMs);
                response.IobDetail.BasalIob = reading.Iob.BasalIob is { } basalIob ? OnBoardRounding.Iob(basalIob) : null;
                response.IobDetail.ExtendedBolusCountedWhole = reading.Iob.ExtendedBolusCountedWhole;
            }

            if (response.CobKnown)
            {
                response.CobDetail = DetailOf(
                    reading.Cob!.ReportedByDevice, reading.Cob.DeviceAlgorithm, reading.Cob.Device,
                    reading.Cob.DeviceHoldsUntil ?? now + DeviceReportedValues.CobRecencyThresholdMs);
            }

            return reading;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error calculating IOB/COB for widget summary");
            response.Iob = 0;
            response.IobKnown = false;
            response.Cob = 0;
            response.CobKnown = false;
            return null;
        }
    }

    private static V4OnBoardDetail DetailOf(bool reportedByDevice, AidAlgorithm? algorithm, string? device, long holdsUntil) =>
        new()
        {
            Source = !reportedByDevice ? OnBoardSource.Calculated
                : algorithm is null ? OnBoardSource.Pump
                : OnBoardSource.Algorithm,
            Algorithm = algorithm,
            Device = reportedByDevice ? device : null,
            HoldsUntilMills = holdsUntil,
        };

    private async Task<ApsSnapshot?> NoneWhenFailedAsync(Task<ApsSnapshot?> cycleRead)
    {
        try
        {
            return await cycleRead;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error reading the newest loop cycle for widget summary");
            return null;
        }
    }

    private static V4LoopStatus? LoopStatusOf(ApsSnapshot? cycle, long now)
    {
        if (cycle is null || cycle.Mills < now - LoopRecentMills)
        {
            return null;
        }

        var enactedMills = ApsStoredColumns.EnactedMills(cycle, DeviceClockSkew.LatestCredible(now.ToUtcDateTime()));
        var failure = ApsStoredColumns.LoopFailure(cycle.LoopJson);
        return new V4LoopStatus
        {
            Algorithm = cycle.AidAlgorithm,
            DataSource = cycle.DataSource,
            CycleMills = cycle.Mills,
            Failure = failure?.Kind,
            FailureReason = failure?.Reason,
            EnactedUntilMills = cycle.Enacted ? enactedMills + LoopEnactedMills : null,
            WarnFromMills = cycle.Mills + LoopWarnMills,
            UrgentFromMills = cycle.Mills + LoopUrgentMills,
            EventualBg = cycle.EventualBg,
            Iob = cycle.Iob is { } iob ? OnBoardRounding.Iob(iob) : null,
            Cob = cycle.Cob is { } cob ? OnBoardRounding.Cob(cob) : null,
            Enacted = cycle is { Enacted: true, EnactedRate: { } rate }
                ? new V4LoopEnacted
                {
                    Mills = enactedMills,
                    Rate = rate,
                    Duration = cycle.EnactedDuration,
                    BolusVolume = cycle.EnactedBolusVolume,
                }
                : null,
        };
    }

    /// <summary>
    /// Sets <see cref="V4SummaryResponse.BasalInjection"/> for a tenant with basal injections and no
    /// temp basals in <see cref="CurrentBasalReader.PumpLookback"/>. Unlike in a delivery over a window
    /// (<see cref="InsulinDeliveryReader.DeliverAsync"/>), a last dose that no longer covers now still shows; it then has no rate.
    /// The rate is the piece of <see cref="StatisticsService.BasalInjectionPieces"/> that covers now.
    /// </summary>
    private async Task ReadBasalInjectionAsync(
        V4SummaryResponse response,
        long now,
        CancellationToken cancellationToken
    )
    {
        var nowUtc = now.ToUtcDateTime();
        var given = (await _insulinDelivery.ReadBasalInjectionsAsync(nowUtc, nowUtc, cancellationToken))
            .Where(bi => bi.Units > 0 && bi.Mills <= now)
            .ToList();
        if (given.Count == 0)
        {
            return;
        }

        var temps = await _insulinDelivery.ReadTempBasalsAsync(nowUtc - CurrentBasalReader.PumpLookback, nowUtc, cancellationToken);
        if (CurrentBasalReader.HasRecentTempBasals(temps, now))
        {
            return;
        }

        var lastDose = given.GroupBy(bi => bi.Mills).MaxBy(g => g.Key)!.ToList();
        var covering = StatisticsService.BasalInjectionPieces(given)
            .FirstOrDefault(p => p.StartMills <= now && p.EndMills > now);

        response.BasalInjection = new V4BasalInjectionStatus
        {
            Units = ScaledRounding.Round(lastDose.Sum(bi => bi.Units), 2),
            Mills = lastDose[0].Mills,
            InsulinName = lastDose
                .Select(bi => bi.InsulinContext?.InsulinName)
                .FirstOrDefault(name => !string.IsNullOrEmpty(name)),
            EstimatedRate = covering?.Rate is double rate ? ScaledRounding.Round(rate, 2) : null,
        };
    }

    private async Task ReadAlarmAsync(
        V4SummaryResponse response,
        SummaryAlarmViewer viewer,
        CancellationToken cancellationToken
    )
    {
        try
        {
            response.Alarm = await _alarms.DisplayedAlarmAsync(viewer.SubjectId, cancellationToken);
            response.AlarmKnown = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error reading the alarm for widget summary");
        }
    }

    /// <summary>
    /// Extract predictions from the most recent APS snapshot
    /// </summary>
    private static void ProcessPredictions(V4SummaryResponse response, ApsSnapshot? latest)
    {
        if (latest is null)
        {
            return;
        }

        if (latest.AidAlgorithm == AidAlgorithm.Loop)
        {
            ExtractLoopPredictions(response, latest);
        }
        else
        {
            ExtractOpenApsPredictions(response, latest);
        }
    }

    /// <summary>
    /// Extract predictions from a Loop APS snapshot
    /// </summary>
    private static void ExtractLoopPredictions(V4SummaryResponse response, ApsSnapshot snapshot)
    {
        var values = DeserializeCurve(snapshot.PredictedDefaultJson);
        if (values == null || values.Count == 0)
        {
            return;
        }

        var startMills = snapshot.PredictedStartMills
            ?? snapshot.Timestamp.ToMills();

        response.Predictions = new V4Predictions
        {
            Values = values,
            StartMills = startMills,
            IntervalMills = CgmIntervalMills,
            Source = "loop",
        };
    }

    /// <summary>
    /// Extract predictions from an OpenAPS/AAPS/Trio APS snapshot
    /// </summary>
    private static void ExtractOpenApsPredictions(V4SummaryResponse response, ApsSnapshot snapshot)
    {
        var values = DeserializeCurve(snapshot.PredictedIobJson)
            ?? DeserializeCurve(snapshot.PredictedDefaultJson)
            ?? DeserializeCurve(snapshot.PredictedCobJson)
            ?? DeserializeCurve(snapshot.PredictedZtJson)
            ?? DeserializeCurve(snapshot.PredictedUamJson);

        if (values == null || values.Count == 0)
        {
            return;
        }

        var startMills = snapshot.PredictedStartMills
            ?? snapshot.Timestamp.ToMills();

        response.Predictions = new V4Predictions
        {
            Values = values,
            StartMills = startMills,
            IntervalMills = CgmIntervalMills,
            Source = "openaps",
        };
    }

    /// <summary>
    /// Deserialize a JSON array of nullable doubles into a list, filtering out nulls
    /// </summary>
    private static List<double>? DeserializeCurve(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            var values = JsonSerializer.Deserialize<List<double?>>(json);
            return values?.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
