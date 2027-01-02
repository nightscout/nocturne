using Nocturne.API.Helpers;
using Nocturne.API.Services.ChartData;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// Service that orchestrates all data fetching and computation for the dashboard chart.
/// Executes a sequential pipeline of <see cref="IChartDataStage"/> instances, each populating
/// the shared <see cref="ChartDataContext"/>, then assembles the final <see cref="DashboardChartData"/>
/// DTO via <see cref="IChartDataAssembler"/>.
/// </summary>
/// <seealso cref="IChartDataService"/>
/// <seealso cref="IChartDataStage"/>
/// <seealso cref="IChartDataAssembler"/>
/// <seealso cref="ChartDataContext"/>
public class ChartDataService : IChartDataService
{
    internal const int TempBasalQueryLimit = 131072;

    private readonly IEnumerable<IChartDataStage> _pipeline;
    private readonly IChartDataAssembler _assembler;
    private readonly IBasalSeriesBuilder _basalSeriesBuilder;
    private readonly ITempBasalRepository _tempBasalRepository;
    private readonly IBolusRepository _bolusRepository;
    private readonly IStateSpanRepository _stateSpanRepository;
    private readonly IExtendedBolusSchedule _extendedBolusSchedule;
    private readonly InsulinDeliveryReader _insulinDelivery;
    private readonly ICategoryReadContext _readContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ChartDataService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="ChartDataService"/>.
    /// </summary>
    /// <param name="pipeline">The ordered sequence of <see cref="IChartDataStage"/> stages to execute.</param>
    /// <param name="assembler">The assembler that converts the completed context into the final DTO.</param>
    /// <param name="basalSeriesBuilder">Builds basal delivery series from temp basals and profile rates.</param>
    /// <param name="tempBasalRepository">Repository for fetching temp basal records.</param>
    /// <param name="bolusRepository">Repository for the extended boluses that a source also reports as temp basals.</param>
    /// <param name="stateSpanRepository">Repository for fetching the override spans that scale the scheduled basal.</param>
    /// <param name="extendedBolusSchedule">The scheduled rate an extended bolus that a source reports as a temp basal runs above.</param>
    /// <param name="insulinDelivery">Reads the pump suspensions, and tells whether a person with no known basal rate is on a pump.</param>
    /// <param name="readContext">Tells where the history the reader may read starts, and whether the reader is a share.</param>
    /// <param name="timeProvider">The clock a temp basal still running stops at.</param>
    /// <param name="logger">The logger instance.</param>
    public ChartDataService(
        IEnumerable<IChartDataStage> pipeline,
        IChartDataAssembler assembler,
        IBasalSeriesBuilder basalSeriesBuilder,
        ITempBasalRepository tempBasalRepository,
        IBolusRepository bolusRepository,
        IStateSpanRepository stateSpanRepository,
        IExtendedBolusSchedule extendedBolusSchedule,
        InsulinDeliveryReader insulinDelivery,
        ICategoryReadContext readContext,
        TimeProvider timeProvider,
        ILogger<ChartDataService> logger
    )
    {
        _pipeline = pipeline;
        _assembler = assembler;
        _basalSeriesBuilder = basalSeriesBuilder;
        _tempBasalRepository = tempBasalRepository;
        _bolusRepository = bolusRepository;
        _stateSpanRepository = stateSpanRepository;
        _extendedBolusSchedule = extendedBolusSchedule;
        _insulinDelivery = insulinDelivery;
        _readContext = readContext;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<DashboardChartData> GetDashboardChartDataAsync(
        long startTime,
        long endTime,
        int intervalMinutes,
        bool includeHealthSeries,
        CancellationToken cancellationToken = default
    )
    {
        var context = new ChartDataContext
        {
            StartTime = startTime,
            EndTime = endTime,
            IntervalMinutes = intervalMinutes,
            IncludeHealthSeries = includeHealthSeries,
        };

        foreach (var stage in _pipeline)
        {
            context = await stage.ExecuteAsync(context, cancellationToken);
        }

        var data = _assembler.Assemble(context);
        data.BasalSeries = await DrawnAsync(data.BasalSeries, startTime, endTime, cancellationToken);
        return data;
    }

    /// <summary>
    /// The series a chart draws: <paramref name="series"/>, or no point when it holds no known or scheduled rate and no sign of a
    /// pump, since the person may then have no basal rate to miss.
    /// </summary>
    private async Task<List<BasalPoint>> DrawnAsync(
        List<BasalPoint> series, long startTime, long endTime, CancellationToken cancellationToken) =>
        series.Count == 0 || series.Any(p => p.Rate is not null || p.ScheduledRate is not null)
        || await _insulinDelivery.ShowsAPumpAsync(startTime.ToUtcDateTime(), endTime.ToUtcDateTime(), cancellationToken)
            ? series
            : [];

    /// <inheritdoc />
    public async Task<List<BasalPoint>> GetBasalSeriesAsync(
        long startTime,
        long endTime,
        CancellationToken cancellationToken = default
    )
    {
        var tempBasals = await GetDisplayTempBasalsAsync(startTime, endTime, cancellationToken);
        return BasalSeriesBuilder.ServedTo(_readContext, await _basalSeriesBuilder.BuildAsync(
            tempBasals,
            startTime,
            endTime,
            await ScheduledBasal.OverridesAsync(
                _stateSpanRepository, ScheduledBasal.ReadStart(tempBasals, startTime), endTime, cancellationToken),
            _readContext.HistoryVisibleFrom(_timeProvider.GetUtcNow().ToUnixTimeMilliseconds()),
            cancellationToken
        ));
    }

    /// <inheritdoc />
    public async Task<BasalSeriesResponse> GetBasalSeriesWithAxisAsync(
        long startTime,
        long endTime,
        CancellationToken cancellationToken = default
    )
    {
        var points = await DrawnAsync(
            await GetBasalSeriesAsync(startTime, endTime, cancellationToken), startTime, endTime, cancellationToken);
        return new BasalSeriesResponse { Points = points, MaxBasalRate = BasalAxis.MaxRate(points) };
    }

    /// <inheritdoc />
    public async Task<List<BasalDeliverySpanDto>> GetBasalDeliverySpansAsync(
        long startTime,
        long endTime,
        CancellationToken cancellationToken = default
    ) => MapBasalDeliverySpans(await GetDisplayTempBasalsAsync(startTime, endTime, cancellationToken));

    #region Internal Helpers

    private async Task<List<TempBasal>> GetDisplayTempBasalsAsync(
        long startTime,
        long endTime,
        CancellationToken cancellationToken
    )
    {
        var window = new ChartDataContext { StartTime = startTime, EndTime = endTime }.SeriesWindow;
        var tempBasals = (await ExtendedBolusCopies.ReadAsync(
            await _tempBasalRepository.GetAsync(
                from: window.TempBasalReadStart.ToUtcDateTime(),
                to: endTime.ToUtcDateTime(),
                device: null,
                source: null,
                limit: TempBasalQueryLimit,
                offset: 0,
                descending: false,
                ct: cancellationToken),
            _bolusRepository, _extendedBolusSchedule, null, endTime.ToUtcDateTime(), cancellationToken)).TempBasals;
        var suspensions = await _insulinDelivery.ReadPumpSuspensionsAsync(
            window.InsulinReadStart.ToUtcDateTime(), endTime.ToUtcDateTime(), cancellationToken);
        return SelectDisplayTempBasals(
            tempBasals, suspensions, startTime, endTime, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// The delivered pieces (<see cref="StatisticsService.ClipOverlappingTempBasals"/>) of
    /// <paramref name="tempBasals"/> and <paramref name="suspensions"/> that overlap the window. <paramref name="tempBasals"/> must reach back before the window, so a record
    /// cancelled before it is cut by the record that cancelled it. A temp still running counts to
    /// <paramref name="nowMills"/>, or to <paramref name="endTime"/> when that comes first: the
    /// live chart asks for a window that ends ahead of now.
    /// </summary>
    internal static List<TempBasal> SelectDisplayTempBasals(
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        long startTime,
        long endTime,
        long nowMills
    ) =>
        StatisticsService.ClipOverlappingTempBasals(tempBasals, suspensions, Math.Min(endTime, nowMills))
            .Where(tb => tb.StartMills <= endTime && tb.EndMills > startTime)
            .ToList();

    /// <summary>
    /// The chart points of <paramref name="readings"/>, which <paramref name="runs"/>
    /// (<see cref="GlucoseGaps.Mark"/> of the same readings in time order) marks as starting a run.
    /// </summary>
    internal static List<GlucosePointDto> BuildGlucoseData(
        List<SensorGlucose> readings,
        GlucoseRuns? runs = null
    )
    {
        var sorted = readings.OrderBy(r => r.Mills).ToList();
        var runStarts = runs?.Starts ?? new bool[sorted.Count];

        return sorted
            .Select((r, i) => new GlucosePointDto
            {
                Time = r.Mills,
                Sgv = r.Mgdl,
                Direction = r.Direction?.ToWireString(),
                DataSource = r.DataSource ?? r.Device,
                StartsRun = runStarts[i],
                OutsideSensorRange = r.OutsideSensorRange,
                UnsmoothedBehindMgdl = r.UnsmoothedBehindMgdl,
            })
            .ToList();
    }

    internal static string BolusMarkerId(Bolus bolus) => bolus.LegacyId ?? bolus.Id.ToString();

    /// <param name="boluses">The boluses to mark.</param>
    /// <param name="drawnTempBasals">The temp basals the basal series is built from.</param>
    internal static List<BolusMarkerDto> BuildBolusMarkers(List<Bolus> boluses, IEnumerable<TempBasal>? drawnTempBasals = null)
    {
        var inBasal = (drawnTempBasals ?? []).Select(t => t.CountedByBolus?.Bolus.Id).OfType<Guid>().ToHashSet();
        var sorted = boluses.Where(b => b.Insulin > 0).OrderBy(b => b.Mills).ToList();

        return sorted
            .Select(b => new BolusMarkerDto
            {
                Time = b.Mills,
                Insulin = b.Insulin,
                TreatmentId = BolusMarkerId(b),
                RecordId = b.Id,
                BolusType = MapV4BolusType(b.BolusType, b.Automatic),
                IsOverride = false,
                DataSource = b.DataSource ?? b.Device,
                ExtendedPartInBasal = inBasal.Contains(b.Id),
            })
            .ToList();
    }

    internal static List<CarbMarkerDto> BuildCarbMarkers(
        List<CarbIntake> carbIntakes,
        TimeZoneInfo? zone
    )
    {
        var sorted = carbIntakes.Where(c => c.Carbs > 0).OrderBy(c => c.Mills).ToList();

        return sorted
            .Select(c => new CarbMarkerDto
            {
                Time = c.Mills,
                Carbs = c.Carbs,
                MealPeriod = GetMealPeriod(c.Mills, zone),
                TreatmentId = c.LegacyId ?? c.Id.ToString(),
                RecordId = c.Id,
                IsOffset = false,
                DataSource = c.DataSource ?? c.Device,
            })
            .ToList();
    }

    internal static List<DeviceEventMarkerDto> BuildDeviceEventMarkers(
        List<DeviceEvent> deviceEvents
    )
    {
        var sorted = deviceEvents.OrderBy(e => e.Mills).ToList();

        return sorted
            .Select(e => new DeviceEventMarkerDto
            {
                Time = e.Mills,
                EventType = e.EventType,
                Notes = e.Notes,
                TreatmentId = e.LegacyId ?? e.Id.ToString(),
                RecordId = e.Id,
                Color = ChartColorMapper.FromDeviceEvent(e.EventType),
                Renewal = DeviceRenewals.KindOf(e.EventType),
                IsInferred = e.IsInferred,
            })
            .ToList();
    }

    internal static List<BgCheckMarkerDto> BuildBgCheckMarkers(List<BGCheck> bgChecks)
    {
        var sorted = bgChecks.Where(b => b.Mgdl > 0).OrderBy(b => b.Mills).ToList();

        return sorted
            .Select(b => new BgCheckMarkerDto
            {
                Time = b.Mills,
                Glucose = b.Mgdl,
                GlucoseType = b.GlucoseType?.ToString(),
                TreatmentId = b.LegacyId ?? b.Id.ToString(),
                RecordId = b.Id,
            })
            .ToList();
    }

    /// <summary>
    /// Maps v4 BolusType enum to the chart BolusType enum.
    /// The v4 model uses a simpler BolusType (Normal, Square, Dual) plus an Automatic flag,
    /// while the chart uses a more granular BolusType derived from legacy event type strings.
    /// </summary>
    internal static Nocturne.Core.Models.BolusType MapV4BolusType(
        Nocturne.Core.Models.V4.BolusType? v4Type,
        bool automatic
    )
    {
        if (automatic)
            return Nocturne.Core.Models.BolusType.AutomaticBolus;

        return v4Type switch
        {
            Nocturne.Core.Models.V4.BolusType.Square => Nocturne.Core.Models.BolusType.ComboBolus,
            Nocturne.Core.Models.V4.BolusType.Dual => Nocturne.Core.Models.BolusType.ComboBolus,
            _ => Nocturne.Core.Models.BolusType.Bolus,
        };
    }

    internal static List<BasalDeliverySpanDto> MapBasalDeliverySpans(
        List<TempBasal> tempBasals
    )
    {
        return WithPieceIds(tempBasals.Where(tb => tb.DeliveredRate() is not null))
            .Select(piece =>
            {
                var (tb, id) = piece;
                var origin = tb.Origin.ToDeliveryOrigin();
                return new BasalDeliverySpanDto
                {
                    Id = id,
                    StartMills = tb.StartMills,
                    EndMills = tb.EndMills,
                    Rate = tb.DeliveredRate()!.Value,
                    Origin = origin,
                    Source = tb.DataSource,
                    FillColor = ChartColorMapper.FillFromBasalOrigin(origin),
                    StrokeColor = ChartColorMapper.StrokeFromBasalOrigin(origin),
                    Drawn = BasalSeriesBuilder.DrawnOf(tb),
                };
            })
            .ToList();
    }

    /// <summary>
    /// When the pump of a status was last in contact: the contact time AAPS sends
    /// (<see cref="PumpStoredColumns.AapsLastContact"/>), else the status's pump clock, or its upload time when it
    /// reports neither. A time ahead of the upload is wrong, since the pump cannot have reported later.
    /// </summary>
    internal static long PumpContactMills(PumpSnapshot pump) =>
        (PumpStoredColumns.AapsLastContact(pump) ?? UploaderTimestamp.ParseUtcDateTime(pump.Clock)) is { } contact
            ? Math.Min(contact.ToMills(), pump.Mills)
            : pump.Mills;

    /// <summary>
    /// The later of the newest pump status's contact (<see cref="PumpContactMills"/>) and
    /// the end of the newest temp basal, or the start of an open one. When that status has the contact time of AAPS a
    /// temp basal counts with its start: AAPS stores a running one with its planned end, which the pump may not have
    /// been in contact for. An extended bolus given beside the basal counts with its start always. A pump running its
    /// scheduled basal has no temp basal to show for it, which AAPS leaves for
    /// long stretches while its devicestatus keeps reporting the pump every loop, so the temp basals alone date the
    /// pump's last contact to whenever the last one ended.
    /// </summary>
    internal static long? LastPumpSyncMills(IEnumerable<TempBasal> tempBasals, PumpSnapshot? latestPump)
    {
        var endIsPlanned = latestPump is not null && PumpStoredColumns.AapsLastContact(latestPump) is not null;
        long? latest = null;
        foreach (var tb in tempBasals)
        {
            var shown = endIsPlanned || tb.ExtendedBolusRate is not null ? tb.StartMills : tb.EndMills ?? tb.StartMills;
            if (latest is null || shown > latest)
                latest = shown;
        }

        if (latestPump is not null)
        {
            var contact = PumpContactMills(latestPump);
            if (latest is null || contact > latest)
                latest = contact;
        }

        return latest;
    }

    internal static List<ChartStateSpanDto> MapTempBasalSpans(
        List<TempBasal> tempBasals
    )
    {
        return WithPieceIds(tempBasals.Where(tb => tb.Origin.ToDeliveryOrigin() == BasalDeliveryOrigin.Manual))
            .Select(piece => new ChartStateSpanDto
            {
                Id = piece.Id,
                Category = StateSpanCategory.PumpMode, // Rendered in dedicated tempBasalSpans list; category is informational
                State = "TempBasal",
                StartMills = piece.Tb.StartMills,
                EndMills = piece.Tb.EndMills,
                Color = ChartColor.InsulinTempBasal,
                Metadata = PercentageOf(piece.Tb),
            })
            .ToList();
    }

    /// <summary>
    /// The percentage a temp basal was set to as a pump shows it (50 is half), beside its rate where that is known;
    /// null for one set as a rate.
    /// </summary>
    private static Dictionary<string, object>? PercentageOf(TempBasal tempBasal)
    {
        if ((tempBasal.ReportedPercent ?? tempBasal.Percent) is not { } percent)
            return null;

        var metadata = new Dictionary<string, object> { ["percent"] = 100 + percent };
        if (tempBasal.DeliveredRate() is { } rate)
            metadata["rate"] = rate;
        return metadata;
    }

    /// <summary>
    /// Each delivered piece with its span id: the piece that starts its record gets the record's id,
    /// and any later piece of a record that a winning stream interrupts gets that id with the piece's
    /// start. The id depends only on the piece, not on the window it is served in, since the chart
    /// joins responses by id.
    /// </summary>
    private static IEnumerable<(TempBasal Tb, string Id)> WithPieceIds(IEnumerable<TempBasal> pieces)
    {
        foreach (var tb in pieces)
        {
            var id = tb.LegacyId ?? tb.Id.ToString();
            yield return (tb, tb.StartMills == tb.RecordStartMills ? id : $"{id}:{tb.StartMills}");
        }
    }

    internal static List<SystemEventMarkerDto> MapSystemEvents(
        IEnumerable<SystemEvent>? systemEvents
    )
    {
        return (systemEvents ?? Enumerable.Empty<SystemEvent>())
            .Select(e => new SystemEventMarkerDto
            {
                Id = e.Id ?? "",
                Time = e.Mills,
                EventType = e.EventType,
                Category = e.Category,
                Code = e.Code,
                Description = e.Description,
                Color = ChartColorMapper.FromSystemEvent(e.EventType),
            })
            .ToList();
    }

    internal static List<TrackerMarkerDto> MapTrackerMarkers(
        IEnumerable<TrackerDefinition> trackerDefs,
        IEnumerable<TrackerInstance> trackerInstances,
        long startTime,
        long endTime
    )
    {
        var defsList = trackerDefs.ToList();
        return trackerInstances
            .Where(i => i.ExpectedEndAt.HasValue)
            .Where(i =>
            {
                var expectedMills = i.ExpectedEndAt!.Value.ToMills();
                return expectedMills >= startTime && expectedMills <= endTime;
            })
            .Select(i =>
            {
                var def = defsList.FirstOrDefault(d => d.Id == i.DefinitionId);
                var category = def?.Category ?? TrackerCategory.Custom;
                var expectedMills = i.ExpectedEndAt!.Value.ToMills();

                return new TrackerMarkerDto
                {
                    Id = i.Id.ToString(),
                    DefinitionId = i.DefinitionId.ToString(),
                    Name = def?.Name ?? "Tracker",
                    Category = category,
                    Time = expectedMills,
                    Icon = def?.Icon,
                    Color = ChartColorMapper.FromTracker(category),
                };
            })
            .OrderBy(m => m.Time)
            .ToList();
    }

    internal static MealPeriod? GetMealPeriod(long mills, TimeZoneInfo? zone)
    {
        if (zone is null)
            return null;

        var time = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(mills), zone);
        return time.Hour switch
        {
            >= 5 and < 11 => MealPeriod.Breakfast,
            >= 11 and < 15 => MealPeriod.Lunch,
            >= 15 and < 17 => MealPeriod.Snack,
            >= 17 and < 21 => MealPeriod.Dinner,
            _ => MealPeriod.LateNight,
        };
    }

    #endregion
}
