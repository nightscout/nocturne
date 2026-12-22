using System.Text.Json;
using Nocturne.API.Reports;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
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
    private readonly IIobCobReader _iobCobReader;
    private readonly InsulinDeliveryReader _insulinDelivery;
    private readonly IApsSnapshotRepository _apsSnapshots;
    private readonly ITrackerRepository _trackerRepository;
    private readonly INotificationV1Service _notificationService;
    private readonly IGlucoseStatusClassifier _statusClassifier;
    private readonly IAlertRepository _alertRepository;
    private readonly ICategoryReadContext _categoryReadContext;
    private readonly TimeProvider _time;
    private readonly ILogger<WidgetSummaryService> _logger;

    /// <summary>
    /// Standard interval for CGM readings (5 minutes in milliseconds)
    /// </summary>
    private const long CgmIntervalMills = 5 * 60 * 1000;

    /// <summary>
    /// How far back a temp basal still marks the tenant as a pump user.
    /// </summary>
    private static readonly TimeSpan PumpLookback = TimeSpan.FromHours(24);

    private const long MinuteMills = 60_000;

    /// <summary>
    /// The most readings read for an hour of history, the newest kept: twice those of a one-minute sensor, as
    /// the chart allows (<see cref="Nocturne.API.Services.ChartData.Stages.DataFetchStage"/>).
    /// </summary>
    private const int MaxReadingsPerHour = 120;

    /// <summary>How old the newest cycle may be before the tenant is read as having no loop.</summary>
    private const long LoopRecentMills = 6 * 60 * MinuteMills;

    private const long LoopEnactedMills = 15 * MinuteMills;
    private const long LoopWarnMills = 30 * MinuteMills;
    private const long LoopUrgentMills = 60 * MinuteMills;

    /// <summary>The longest temp basal a loop enacts.</summary>
    private static readonly TimeSpan LongestEnactedTemp = TimeSpan.FromHours(2);

    /// <summary>Every cycle of <see cref="LongestEnactedTemp"/> for a loop that runs each minute.</summary>
    private const int MaxCyclesOfEnactedTemp = 120;

    public WidgetSummaryService(
        IEntryService entryService,
        ICanonicalGlucoseService canonicalGlucose,
        IIobCobReader iobCobReader,
        InsulinDeliveryReader insulinDelivery,
        IApsSnapshotRepository apsSnapshots,
        ITrackerRepository trackerRepository,
        INotificationV1Service notificationService,
        IGlucoseStatusClassifier statusClassifier,
        IAlertRepository alertRepository,
        ICategoryReadContext categoryReadContext,
        TimeProvider timeProvider,
        ILogger<WidgetSummaryService> logger
    )
    {
        _time = timeProvider;
        _entryService = entryService;
        _canonicalGlucose = canonicalGlucose;
        _iobCobReader = iobCobReader;
        _insulinDelivery = insulinDelivery;
        _apsSnapshots = apsSnapshots;
        _trackerRepository = trackerRepository;
        _notificationService = notificationService;
        _statusClassifier = statusClassifier;
        _alertRepository = alertRepository;
        _categoryReadContext = categoryReadContext;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<V4SummaryResponse> GetSummaryAsync(
        int hours = 0,
        bool includePredictions = false,
        CancellationToken cancellationToken = default
    )
    {
        var currentTime = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var response = new V4SummaryResponse
        {
            ServerMills = currentTime,
        };

        // Fetch data sequentially (EF Core DbContext is not thread-safe)
        ProcessGlucoseReadings(response, await ReadGlucoseAsync(hours, currentTime, cancellationToken));
        await ClassifyCurrentReadingAsync(response, currentTime, cancellationToken);
        await FillCurrentDeltaAsync(response, cancellationToken);

        // Calculate IOB and COB using v4 types
        var onBoard = await CalculateIobCobAsync(response, cancellationToken);

        var newestCycle = await ReadNewestCycleAsync(currentTime, cancellationToken);
        response.Loop = LoopStatusOf(newestCycle, currentTime);
        if (onBoard is not null)
        {
            response.Basal = await ReadBasalAsync(onBoard.Inputs, newestCycle, currentTime, cancellationToken);
        }

        await ReadBasalInjectionAsync(response, currentTime, cancellationToken);

        if (_categoryReadContext.IsShare)
        {
            return response;
        }

        // Process tracker statuses
        var trackerInstances = await _trackerRepository.GetActiveInstancesAsync(cancellationToken);
        response.Trackers = TrackerStatusCondenser.Condense(trackerInstances, _time.GetUtcNow().UtcDateTime);

        // Get alarm state
        await ProcessAlarmStateAsync(response, cancellationToken);

        // Include predictions if requested
        if (includePredictions)
        {
            ProcessPredictions(response, newestCycle);
        }

        return response;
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
    /// Sets the newest of <paramref name="entries"/> as the current reading and the others as the history.
    /// </summary>
    private static void ProcessGlucoseReadings(V4SummaryResponse response, List<Entry> entries)
    {
        if (!entries.Any())
        {
            return;
        }

        var currentEntry = entries.First();
        response.Current = MapEntryToGlucoseReading(currentEntry);

        response.History = entries
            .Where(e => e.Id != currentEntry.Id)
            .OrderBy(e => e.Mills)
            .Select(MapEntryToGlucoseReading)
            .ToList();
    }

    private async Task ClassifyCurrentReadingAsync(
        V4SummaryResponse response,
        long currentTime,
        CancellationToken cancellationToken
    )
    {
        response.StaleAfterMills = (long)_statusClassifier.StaleAfter.TotalMilliseconds;

        if (response.Current is not { } current)
        {
            return;
        }

        // Every member classifies against the tenant's rules, as the People page and the status settings do.
        try
        {
            var thresholds = _categoryReadContext.IsShare
                ? _statusClassifier.Defaults
                : _statusClassifier.ResolveThresholds(
                    await _alertRepository.GetEnabledRulesAsync(cancellationToken));
            current.Status = _statusClassifier.Classify(
                current.Sgv,
                current.Mills.ToUtcDateTime(),
                lastReadingAt: null,
                thresholds,
                currentTime.ToUtcDateTime());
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

    private async Task FillCurrentDeltaAsync(V4SummaryResponse response, CancellationToken cancellationToken)
    {
        if (response.Current is not { } current)
        {
            return;
        }

        current.Delta = null;
        try
        {
            var latest = await _canonicalGlucose.GetLatestTrustedAsync(cancellationToken);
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
            response.NoInsulinActionTime = reading.NoInsulinActionTime;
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

    private async Task<ApsSnapshot?> ReadNewestCycleAsync(long now, CancellationToken cancellationToken)
    {
        try
        {
            return (await _apsSnapshots.GetAsync(
                from: null, to: DeviceClockSkew.LatestCredible(now.ToUtcDateTime()), device: null, source: null,
                limit: 1, offset: 0, descending: true, ct: cancellationToken)).FirstOrDefault();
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
    /// The basal that runs at <paramref name="now"/>: the delivered piece that covers it
    /// (<see cref="StatisticsService.ClipOverlappingTempBasals"/>), else a temp basal the loop enacted when it
    /// uploads no temp basal records, else the schedule. Null when none of them gives a rate, and when the piece
    /// that covers now has none: its delivery is unknown (<see cref="TempBasal.Rate"/>).
    /// </summary>
    /// <remarks>
    /// A share is served the piece of a temp basal record or nothing. The database hides the suspensions and the
    /// schedule from it, so an enacted temp could be one the pump did not run, and a time no record covers is unknown.
    /// A suspension fills only the time no record covers, so the piece of a record is the one its owner is served.
    /// A share limited to the last 24 hours does not see a record that began before them. Where two sources overlap,
    /// that can change which one <see cref="StatisticsService.ClipOverlappingTempBasals"/> ranks first, so its rate
    /// can be the other source's, as for a history-clamped member.
    /// </remarks>
    private async Task<V4BasalStatus?> ReadBasalAsync(
        IobCobInputs inputs,
        ApsSnapshot? newestCycle,
        long now,
        CancellationToken cancellationToken)
    {
        try
        {
            var piece = StatisticsService
                .ClipOverlappingTempBasals(inputs.TempBasals, inputs.Suspensions, now + 1)
                .FirstOrDefault(p => p.StartMills <= now && p.EndMills > now);
            var pumpRate = piece?.Origin == TempBasalOrigin.Suspended ? 0 : piece?.Rate;
            if (piece is not null && pumpRate is null)
            {
                return null;
            }

            var holdLimit = now + DeviceReportedValues.RecencyThresholdMs;
            if (_categoryReadContext.IsShare)
            {
                if (piece is null)
                {
                    return null;
                }

                var recorded = BasalOfRecord(piece, pumpRate!.Value, inputs.TempBasals);
                recorded.HoldsUntilMills = Math.Min(recorded.EndMills ?? long.MaxValue, holdLimit);
                return recorded;
            }

            var schedule = await _insulinDelivery.ReadBasalScheduleAsync(
                now.ToUtcDateTime(), (holdLimit + 1).ToUtcDateTime(), cancellationToken);
            var scheduled = new ScheduledBasal(schedule.Segments, schedule.Overrides);

            var basal = pumpRate is { } delivered
                ? BasalOfRecord(piece!, delivered, inputs.TempBasals)
                : await ReadEnactedTempAsync(inputs, newestCycle, now, cancellationToken) is { } enacted
                    ? new V4BasalStatus
                    {
                        Rate = enacted.Rate,
                        Origin = BasalDeliveryOrigin.Algorithm,
                        ScheduledRate = scheduled.At(now),
                        StartMills = enacted.StartMills,
                        EndMills = enacted.EndMills,
                    }
                    : scheduled.At(now) is { } rate
                        ? new V4BasalStatus { Rate = rate, Origin = BasalDeliveryOrigin.Inferred, ScheduledRate = rate }
                        : null;
            if (basal is null)
            {
                return null;
            }

            if (piece is not null)
            {
                basal.ScheduledRate = scheduled.Under(piece, now);
            }

            basal.Rate = ScaledRounding.Round(basal.Rate, 3);
            basal.ScheduledRate = basal.ScheduledRate is { } own ? ScaledRounding.Round(own, 3) : null;
            basal.ProfileName = ProfileAt(schedule, now);
            basal.HoldsUntilMills = Math.Min(
                basal.EndMills ?? long.MaxValue, NextScheduleChange(schedule, scheduled, now, holdLimit) ?? holdLimit);
            return basal;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error reading the current basal for widget summary");
            return null;
        }
    }

    private static V4BasalStatus BasalOfRecord(TempBasal piece, double rate, List<TempBasal> records) =>
        new()
        {
            Rate = ScaledRounding.Round(rate, 3),
            Origin = piece.Origin.ToDeliveryOrigin(),
            StartMills = piece.RecordStartMills,
            EndMills = records.Find(t => t.Id == piece.Id && t.StartMills == piece.RecordStartMills)?.EndMills,
        };

    private static string? ProfileAt(ProfileBasalSchedule schedule, long mills) =>
        schedule.Segments.FirstOrDefault(s => s.StartMills <= mills && s.EndMills > mills).ProfileName;

    /// <summary>When the scheduled rate or the profile first differs from the one at <paramref name="now"/>, up to <paramref name="until"/>.</summary>
    private static long? NextScheduleChange(ProfileBasalSchedule schedule, ScheduledBasal scheduled, long now, long until)
    {
        var current = (scheduled.At(now), ProfileAt(schedule, now));
        return schedule.Segments.SelectMany(s => new[] { s.StartMills, s.EndMills })
            .Concat(schedule.Overrides.SelectMany(o => new[] { o.Start, o.End }))
            .Where(t => t > now && t <= until)
            .Order()
            .Select(t => (long?)t)
            .FirstOrDefault(t => (scheduled.At(t!.Value), ProfileAt(schedule, t.Value)) != current);
    }

    private readonly record struct EnactedTemp(double Rate, long StartMills, long EndMills);

    /// <summary>
    /// The temp basal of the newest command a loop enacted, while it runs, for a loop that uploads its
    /// cycles and no treatments. A command with no length cancels, so nothing runs. Null for a tenant with temp
    /// basal records in <see cref="PumpLookback"/>.
    /// </summary>
    private async Task<EnactedTemp?> ReadEnactedTempAsync(
        IobCobInputs inputs, ApsSnapshot? newestCycle, long now, CancellationToken cancellationToken)
    {
        var from = now.ToUtcDateTime() - LongestEnactedTemp;
        if (newestCycle is null || newestCycle.Timestamp < from || HasRecentTempBasals(inputs.TempBasals, now))
        {
            return null;
        }

        var newest = CommandsTemp(newestCycle)
            ? newestCycle
            : (await _apsSnapshots.GetAsync(
                from: from, to: newestCycle.Timestamp, device: null, source: null,
                limit: MaxCyclesOfEnactedTemp, offset: 0, descending: true, ct: cancellationToken))
                .FirstOrDefault(CommandsTemp);
        if (newest is not { EnactedRate: { } rate, EnactedDuration: { } minutes and > 0 })
        {
            return null;
        }

        var start = ApsStoredColumns.EnactedMills(newest, DeviceClockSkew.LatestCredible(now.ToUtcDateTime()));
        var end = start + minutes * MinuteMills;
        return end > now ? new EnactedTemp(rate, start, end) : null;
    }

    private static bool CommandsTemp(ApsSnapshot cycle) =>
        cycle is { Enacted: true, EnactedRate: not null, EnactedDuration: not null };

    private static bool HasRecentTempBasals(IEnumerable<TempBasal> temps, long now) =>
        StatisticsService.DeliveredWithin(temps, PumpSuspensions.None, now.ToUtcDateTime() - PumpLookback, now).Count > 0;

    /// <summary>
    /// Sets <see cref="V4SummaryResponse.BasalInjection"/> for a tenant with basal injections and no
    /// temp basals in <see cref="PumpLookback"/>. Unlike in a delivery over a window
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

        var temps = await _insulinDelivery.ReadTempBasalsAsync(nowUtc - PumpLookback, nowUtc, cancellationToken);
        if (HasRecentTempBasals(temps, now))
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

    /// <summary>
    /// Process alarm state from notification service
    /// </summary>
    private async Task ProcessAlarmStateAsync(
        V4SummaryResponse response,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Get admin notifications which may include active alarms
            var adminNotifies = await _notificationService.GetAdminNotifiesAsync(
                null, // No subject filter for alarms
                cancellationToken
            );

            if (adminNotifies?.Message?.Notifies?.Any() == true)
            {
                // Find the most recent/active notification
                // Note: AdminNotification doesn't have alarm-specific fields like Level/Group
                // This is a simplified version - for full alarm support, integrate with the alert system
                var activeNotification = adminNotifies.Message.Notifies
                    .OrderByDescending(n => n.LastRecorded)
                    .FirstOrDefault();

                if (activeNotification != null)
                {
                    // Create a basic alarm state from the admin notification
                    response.Alarm = new V4AlarmState
                    {
                        Level = 1, // Default level for admin notifications
                        Type = "admin",
                        Message = activeNotification.Title,
                        TriggeredMills = activeNotification.LastRecorded,
                        IsSilenced = false,
                        SilenceExpiresMills = null,
                    };
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error processing alarm state for widget summary");
            // Alarm state is optional, continue without it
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
