using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ChartData;

/// <summary>
/// Immutable data envelope passed sequentially through each <see cref="IChartDataStage"/>
/// in the chart data pipeline. Each stage produces a new instance via <see langword="with"/>
/// expressions and leaves the previous instance unchanged.
/// </summary>
/// <remarks>
/// Stage ordering and responsibilities:
/// <list type="number">
///   <item><see cref="Stages.ProfileLoadStage"/>: populates <see cref="Zone"/>, <see cref="Thresholds"/>, and <see cref="DefaultBasalRate"/>.</item>
///   <item><see cref="Stages.DataFetchStage"/> — populates all raw data collections.</item>
///   <item><see cref="Stages.IobCobComputeStage"/> — computes IOB/COB series and basal series from v4 Bolus/CarbIntake/TempBasal records, with 1-minute memory cache keyed by tenant + data fingerprint.</item>
///   <item><see cref="Stages.DtoMappingStage"/> — converts raw data to chart-ready DTOs (markers, spans, glucose points).</item>
/// </list>
/// All timestamp properties use Unix milliseconds to match the mills-first domain convention.
/// </remarks>
public sealed record ChartDataContext
{
    // === Request parameters ===

    /// <summary>Start of the requested chart window in Unix milliseconds.</summary>
    public long StartTime { get; init; }

    /// <summary>End of the requested chart window in Unix milliseconds.</summary>
    public long EndTime { get; init; }

    /// <summary>IOB/COB time-series resolution in minutes.</summary>
    public int IntervalMinutes { get; init; }

    /// <summary>The IOB/COB series' ticks, from <see cref="StartTime"/> to <see cref="EndTime"/>, and the bounds its inputs are read over.</summary>
    public IobCobSeriesWindow SeriesWindow => new(StartTime, EndTime, IntervalMinutes * 60 * 1000L);

    /// <summary>
    /// Whether to fetch and map <see cref="HeartRateSeries"/> and <see cref="StepSeries"/>, both raw
    /// high-density readings.
    /// </summary>
    public bool IncludeHealthSeries { get; init; } = true;

    // === Zone and profile-derived config (set by ProfileLoadStage) ===

    /// <summary>The tenant's local zone, or null when it has no usable one (see <see cref="Analytics.TenantClockResolver"/>).</summary>
    public TimeZoneInfo? Zone { get; init; }

    /// <summary>Glucose threshold values derived from the active profile.</summary>
    public ChartThresholdsDto Thresholds { get; init; } = new();

    /// <summary>The scheduled basal rate from the active profile (U/hr), or null where no schedule is in force.</summary>
    public double? DefaultBasalRate { get; init; }

    // === Raw fetched data (set by DataFetchStage) ===

    /// <summary>The canonical readings the pipeline computes from (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>).</summary>
    public IReadOnlyList<SensorGlucose> SensorGlucoseList { get; init; } = [];

    /// <summary>The canonical readings the sensor marked invalid: drawn, marked, and used for nothing else.</summary>
    public IReadOnlyList<SensorGlucose> InvalidSensorGlucoseList { get; init; } = [];

    /// <summary>The last canonical reading with a usable value within <see cref="Nocturne.Core.Clinical.Statistics.GlucoseGaps.LookBackMinutes"/> before the window, which the first reading in it is judged against for a gap.</summary>
    public SensorGlucose? SensorGlucoseBefore { get; init; }
    public IReadOnlyList<Bolus> BolusList { get; init; } = [];

    /// <summary>Boluses filtered to the display window (StartTime..EndTime).</summary>
    public IReadOnlyList<Bolus> DisplayBoluses { get; init; } = [];

    public IReadOnlyList<CarbIntake> CarbIntakeList { get; init; } = [];

    /// <summary>Carb intakes filtered to the display window (StartTime..EndTime).</summary>
    public IReadOnlyList<CarbIntake> DisplayCarbIntakes { get; init; } = [];

    public IReadOnlyList<BGCheck> BgCheckList { get; init; } = [];
    public IReadOnlyList<DeviceEvent> DeviceEventList { get; init; } = [];
    public IReadOnlyList<TempBasal> TempBasalList { get; init; } = [];

    /// <summary>The pump suspensions over the time <see cref="TempBasalList"/> was read over.</summary>
    public PumpSuspensions Suspensions { get; init; } = PumpSuspensions.None;

    /// <summary>
    /// Temp basals as delivered that overlap the display window (StartTime..EndTime), which every
    /// reader of the window's basal delivery reads.
    /// </summary>
    public IReadOnlyList<TempBasal> DisplayTempBasals { get; init; } = [];

    /// <summary>When the data was fetched: a temp basal still running delivers up to here, or to <see cref="EndTime"/> when that comes first.</summary>
    public long NowMills { get; init; } = long.MaxValue;

    /// <summary>
    /// APS snapshot IOB/COB points covering the buffer window, ascending by timestamp. Carries the
    /// IOB/COB the AID system reported, which the IOB/COB series prefers over its own recomputation.
    /// </summary>
    public IReadOnlyList<ApsIobCobPoint> ApsSnapshotList { get; init; } = [];

    /// <summary>Pump snapshot IOB points covering the buffer window, ascending by timestamp.</summary>
    public IReadOnlyList<PumpIobPoint> PumpIobPointList { get; init; } = [];
    public IReadOnlyList<BasalInjection> BasalInjectionList { get; init; } = [];

    /// <summary>The newest status the pump itself reported at or before <see cref="EndTime"/>.</summary>
    public PumpSnapshot? LatestPumpSnapshot { get; init; }

    /// <summary>State spans keyed by category, populated from a batched repository query.</summary>
    public IReadOnlyDictionary<StateSpanCategory, IEnumerable<StateSpan>> StateSpans { get; init; }
        = new Dictionary<StateSpanCategory, IEnumerable<StateSpan>>();

    /// <summary>Override scale factors covering the buffer window, which IOB and COB are read against.</summary>
    public IReadOnlyList<ScaleFactorInterval> Overrides { get; init; } = [];

    public IReadOnlyList<SystemEvent> SystemEvents { get; init; } = [];
    public IReadOnlyList<TrackerDefinition> Trackers { get; init; } = [];
    public IReadOnlyList<TrackerInstance> RunningTrackers { get; init; } = [];
    public IReadOnlyList<HeartRate> HeartRateList { get; init; } = [];
    public IReadOnlyList<StepCount> StepCountList { get; init; } = [];
    public IReadOnlyList<FluidIntake> FluidIntakeList { get; init; } = [];
    public IReadOnlyList<SleepSession> SleepSessions { get; init; } = [];

    // === Computed series (set by computation stages) ===

    public List<TimeSeriesPoint> IobSeries { get; init; } = [];
    public List<TimeSeriesPoint> CobSeries { get; init; } = [];
    public IReadOnlyList<MissingTherapySetting>? CobMissingSettings { get; init; }

    /// <inheritdoc cref="DashboardChartData.IobMissingSettings"/>
    public IReadOnlyList<MissingTherapySetting>? IobMissingSettings { get; init; }

    public double MinIob { get; init; }
    public double MaxIob { get; init; }
    public double MaxCob { get; init; }
    public List<BasalPoint> BasalSeries { get; init; } = [];
    public double MaxBasalRate { get; init; }
    public List<GlucosePointDto> GlucoseData { get; init; } = [];
    public List<GlucosePointDto> InvalidGlucoseData { get; init; } = [];
    public double GlucoseGapLimitMinutes { get; init; }

    // === Markers (set by DtoMappingStage) ===

    public List<BolusMarkerDto> BolusMarkers { get; init; } = [];
    public List<CarbMarkerDto> CarbMarkers { get; init; } = [];
    public List<BgCheckMarkerDto> BgCheckMarkers { get; init; } = [];
    public List<DeviceEventMarkerDto> DeviceEventMarkers { get; init; } = [];
    public List<BasalInjectionMarkerDto> BasalInjectionMarkers { get; init; } = [];
    public List<SystemEventMarkerDto> SystemEventMarkers { get; init; } = [];
    public List<TrackerMarkerDto> TrackerMarkers { get; init; } = [];

    // === Spans (set by DtoMappingStage) ===

    public List<ChartStateSpanDto> PumpModeSpans { get; init; } = [];
    public List<ChartStateSpanDto> ProfileSpans { get; init; } = [];

    /// <summary>The stretches of the window each profile activation applies over.</summary>
    public IReadOnlyList<ResolvedProfileSegment> ProfileSegments { get; init; } = [];
    public List<ChartStateSpanDto> OverrideSpans { get; init; } = [];
    public List<ChartTemporaryTargetDto> TemporaryTargetSpans { get; init; } = [];
    public List<ChartStateSpanDto> ActivitySpans { get; init; } = [];
    public List<ChartStateSpanDto> DataExclusionSpans { get; init; } = [];
    public List<ChartStateSpanDto> TempBasalSpans { get; init; } = [];
    public List<BasalDeliverySpanDto> BasalDeliverySpans { get; init; } = [];

    /// <inheritdoc cref="DashboardChartData.LastPumpSyncMills"/>
    public long? LastPumpSyncMills { get; init; }

    // === Health series (set by DtoMappingStage) ===

    public List<HeartRatePointDto> HeartRateSeries { get; init; } = [];
    public List<StepBubbleDto> StepSeries { get; init; } = [];
    public List<FluidMarkerDto> FluidMarkers { get; init; } = [];
}
