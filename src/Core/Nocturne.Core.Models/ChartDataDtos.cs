using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Complete dashboard chart data response.
/// Contains all pre-computed data needed to render the glucose chart in a single payload.
/// </summary>
/// <remarks>
/// All data is server-computed following the "backend is source of truth" principle.
/// Colors are assigned as <see cref="ChartColor"/> values that map to CSS custom properties on the frontend.
/// </remarks>
/// <seealso cref="Entry"/>
/// <seealso cref="Treatment"/>
/// <seealso cref="StateSpan"/>
/// <seealso cref="SystemEvent"/>
public class DashboardChartData
{
    /// <summary>
    /// The read scopes of the categories the caller's access left out: what is drawn from them is empty whether or not
    /// there is any, and its axis bounds are 0.
    /// </summary>
    public List<string> WithheldCategories { get; set; } = [];

    // === Time series ===

    /// <summary>Insulin on Board time series (timestamp + IOB value).</summary>
    public List<TimeSeriesPoint> IobSeries { get; set; } = new();

    /// <summary>Carbs on Board time series (timestamp + COB value).</summary>
    public List<TimeSeriesPoint> CobSeries { get; set; } = new();

    /// <summary>
    /// Basal rate time series with scheduled rate and delivery origin. A point with no rate starts time whose basal is
    /// not known. Empty when no rate is known and nothing shows that the person is on a pump.
    /// </summary>
    public List<BasalPoint> BasalSeries { get; set; } = new();

    /// <summary>The scheduled basal rate from the active profile (U/hr), or null where no schedule is in force.</summary>
    public double? DefaultBasalRate { get; set; }

    /// <summary>Maximum basal rate in the time window, used for Y-axis scaling.</summary>
    [Required]
    public double MaxBasalRate { get; set; }

    /// <summary>Lowest IOB value in the time window, and never above 0, used for Y-axis scaling.</summary>
    [Required]
    public double MinIob { get; set; }

    /// <summary>Maximum IOB value in the time window, used for Y-axis scaling.</summary>
    [Required]
    public double MaxIob { get; set; }

    /// <summary>Maximum COB value in the time window, used for Y-axis scaling.</summary>
    [Required]
    public double MaxCob { get; set; }

    /// <summary>
    /// Every setting whose absence made an <see cref="IobSeries"/> value null in the window, as
    /// <see cref="Nocturne.Core.Models.Widget.V4SummaryResponse.IobMissingSettings"/>; null when none is.
    /// </summary>
    public IReadOnlyList<MissingTherapySetting>? IobMissingSettings { get; set; }

    /// <summary>
    /// Every setting whose absence made a <see cref="CobSeries"/> value null in the window, as
    /// <see cref="Nocturne.Core.Models.Widget.V4SummaryResponse.CobMissingSettings"/>; null when none is.
    /// </summary>
    public IReadOnlyList<MissingTherapySetting>? CobMissingSettings { get; set; }

    // === Glucose data ===

    /// <summary>Glucose readings from <see cref="Entry"/> records.</summary>
    public List<GlucosePointDto> GlucoseData { get; set; } = new();

    /// <summary>
    /// Three local cadences of the stream at the end of <see cref="GlucoseData"/>. A reading added
    /// after this payload is marked against it.
    /// </summary>
    public double GlucoseGapLimitMinutes { get; set; }

    /// <summary>
    /// Readings the sensor marked invalid, drawn marked and left out of <see cref="GlucoseData"/> and
    /// everything computed from it.
    /// </summary>
    public List<GlucosePointDto> InvalidGlucoseData { get; set; } = new();

    /// <summary>
    /// The highest reading of <see cref="GlucoseData"/> and <see cref="InvalidGlucoseData"/> in mg/dL;
    /// null when the window holds none.
    /// </summary>
    public double? GlucoseMax => GlucosePointDto.Highest(GlucoseData, InvalidGlucoseData);

    /// <summary>Glucose threshold configuration derived from the active <see cref="Profile"/>.</summary>
    public ChartThresholdsDto Thresholds { get; set; } = new();

    // === Treatment markers ===

    /// <summary>Bolus insulin markers from <see cref="Treatment"/> records.</summary>
    public List<BolusMarkerDto> BolusMarkers { get; set; } = new();

    /// <summary>Carbohydrate intake markers from <see cref="Treatment"/> records.</summary>
    public List<CarbMarkerDto> CarbMarkers { get; set; } = new();

    /// <summary>Device event markers (site changes, sensor starts) from <see cref="Treatment"/> records.</summary>
    public List<DeviceEventMarkerDto> DeviceEventMarkers { get; set; } = new();

    /// <summary>Blood glucose check markers from <see cref="Treatment"/> records.</summary>
    public List<BgCheckMarkerDto> BgCheckMarkers { get; set; } = new();

    /// <summary>
    /// The notes of the window, newest first. Only the dashboard chart endpoint fills it, and never for a share link or a guest link.
    /// </summary>
    public List<ChartNoteDto> Notes { get; set; } = new();

    // === State spans ===

    /// <summary>Pump mode spans from <see cref="StateSpan"/> records with <see cref="StateSpanCategory.PumpMode"/>, and loop suspensions as <see cref="PumpModeState.Off"/>.</summary>
    public List<ChartStateSpanDto> PumpModeSpans { get; set; } = new();

    /// <summary>
    /// The stretches of the window each profile activation applies over, each carrying its
    /// <see cref="ChartStateSpanDto.ProfileActivation"/>.
    /// </summary>
    public List<ChartStateSpanDto> ProfileSpans { get; set; } = new();

    /// <summary>Override spans from <see cref="StateSpan"/> records with <see cref="StateSpanCategory.Override"/>.</summary>
    public List<ChartStateSpanDto> OverrideSpans { get; set; } = new();

    /// <summary>
    /// Temporary targets from <see cref="StateSpan"/> records with
    /// <see cref="StateSpanCategory.TemporaryTarget"/>, cancelled ones left out.
    /// </summary>
    public List<ChartTemporaryTargetDto> TemporaryTargetSpans { get; set; } = new();

    /// <summary>Activity spans (exercise, illness, travel, sleep sessions) merged from state spans and sleep data.</summary>
    public List<ChartStateSpanDto> ActivitySpans { get; set; } = new();

    /// <summary>
    /// The <see cref="StateSpanCategory.DataExclusion"/> spans of the window, of every state: the time statistics leave
    /// out. The chart shades them and still draws their readings.
    /// </summary>
    public List<ChartStateSpanDto> DataExclusionSpans { get; set; } = new();

    /// <summary>Temporary basal spans from legacy <see cref="Treatment"/> temp basal records.</summary>
    public List<ChartStateSpanDto> TempBasalSpans { get; set; } = new();

    /// <summary>Basal delivery spans with rate and origin information.</summary>
    public List<BasalDeliverySpanDto> BasalDeliverySpans { get; set; } = new();

    /// <summary>
    /// When the pump was last known to be in contact, as of the end of the window: the later of the
    /// pump clock of the newest pump status and the end of the newest basal delivery span. Null when
    /// there is neither.
    /// </summary>
    public long? LastPumpSyncMills { get; set; }

    // === Basal injection markers ===

    /// <summary>Discrete long-acting basal injection markers from <see cref="V4.BasalInjection"/> records.</summary>
    public List<BasalInjectionMarkerDto> BasalInjectionMarkers { get; set; } = new();

    // === System events ===

    /// <summary>System event markers (alarms, warnings) from <see cref="SystemEvent"/> records.</summary>
    public List<SystemEventMarkerDto> SystemEventMarkers { get; set; } = new();

    // === Tracker markers ===

    /// <summary>Tracker markers (consumable ages, appointments) for chart overlay.</summary>
    public List<TrackerMarkerDto> TrackerMarkers { get; set; } = new();

    // === Health data ===

    /// <summary>Heart rate time series for background chart overlay.</summary>
    public List<HeartRatePointDto> HeartRateSeries { get; set; } = new();

    /// <summary>Step count series for background chart bubble overlay.</summary>
    public List<StepBubbleDto> StepSeries { get; set; } = new();

    /// <summary>Each fluid intake record in the window, as a marker.</summary>
    public List<FluidMarkerDto> FluidMarkers { get; set; } = new();
}

/// <summary>
/// The basal delivery series of a window and the upper limit of the axis it is drawn on.
/// </summary>
public class BasalSeriesResponse
{
    [Required]
    public List<BasalPoint> Points { get; set; } = new();

    /// <summary>Upper limit of the basal axis, as <see cref="DashboardChartData.MaxBasalRate"/>.</summary>
    [Required]
    public double MaxBasalRate { get; set; }
}

/// <summary>
/// Glucose threshold configuration for the dashboard chart.
/// </summary>
/// <remarks>
/// <see cref="Low"/>/<see cref="High"/>/<see cref="VeryLow"/>/<see cref="VeryHigh"/> are the fixed
/// clinical glycemic band used to color readings (Very Low / Low / In Range / High / Very High) and
/// draw the in-range reference lines — they are independent of the patient's personal target.
/// <see cref="TargetLow"/>/<see cref="TargetHigh"/> carry the personal BG target from the active
/// profile, shown as a separate reference line; null when no profile is available.
/// </remarks>
public record ChartThresholdsDto
{
    public double Low { get; init; }
    public double High { get; init; }
    public double VeryLow { get; init; }
    public double VeryHigh { get; init; }

    /// <summary>Personal BG target lower bound (mg/dL) from the active profile; null when no profile.</summary>
    public double? TargetLow { get; init; }

    /// <summary>Personal BG target upper bound (mg/dL) from the active profile; null when no profile.</summary>
    public double? TargetHigh { get; init; }
}

/// <summary>
/// A single data point in a time series (IOB, COB).
/// </summary>
public class TimeSeriesPoint
{
    public long Timestamp { get; set; }

    /// <summary>Null while the value is unknown, which the chart draws as a gap.</summary>
    public double? Value { get; set; }

    /// <summary>
    /// As <see cref="IobResult.ExtendedBolusCountedWhole"/>; false for carbs, and for insulin a device reported.
    /// </summary>
    public bool ExtendedBolusCountedWhole { get; set; }
}

/// <summary>
/// A basal rate data point with scheduled rate comparison and delivery origin.
/// </summary>
/// <seealso cref="BasalDeliveryOrigin"/>
/// <seealso cref="ChartColor"/>
public class BasalPoint
{
    public long Timestamp { get; set; }

    /// <summary>
    /// The basal rate from this point to the next, or <c>null</c> where it is not known
    /// (<see cref="BasalDeliveryOrigin.Unknown"/>).
    /// </summary>
    public double? Rate { get; set; }

    /// <summary>
    /// The rate the basal schedule called for at this instant, or <c>null</c> when no schedule
    /// covers it. A null is no scheduled rate: it is not <see cref="Rate"/>, and nothing stands in for it.
    /// </summary>
    public double? ScheduledRate { get; set; }

    /// <summary>
    /// The part of <see cref="Rate"/> above <see cref="ScheduledRate"/> that is an extended bolus delivered as a temp
    /// basal, which <see cref="FillColor"/> then colors; <c>null</c> where there is none.
    /// </summary>
    public double? ExtendedBolusRate { get; set; }

    /// <summary>
    /// The basal part of <see cref="Rate"/>, to three decimals: without the <see cref="ExtendedBolusRate"/>, as every
    /// total counts it.
    /// </summary>
    [JsonIgnore]
    public double? BasalRate => Rate is { } rate ? ScaledRounding.Round(rate - (ExtendedBolusRate ?? 0), 3) : null;

    /// <inheritdoc cref="CountedBolusDrawingDto"/>
    public CountedBolusDrawingDto? Drawn { get; set; }

    /// <summary><see cref="TempBasal.IsMomentary"/> of the temp basal delivered here.</summary>
    [JsonIgnore]
    public bool IsMomentary { get; set; }

    public BasalDeliveryOrigin Origin { get; set; }

    /// <summary>The origin of the temp basal an extended bolus ran over (<see cref="V4.TempBasal.Beside"/>), for the reports that split the basal by who set it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public BasalDeliveryOrigin? BesideOrigin { get; set; }
    public ChartColor FillColor { get; set; }
    public ChartColor StrokeColor { get; set; }
}

/// <summary>
/// How basal delivery is drawn where a bolus of another source is the same insulin as what the pump gave above the
/// schedule. The bolus counts that insulin, so the point or span itself leaves it out; <c>null</c> on any other. Each
/// member is drawn in place of the one of its name. Never for a sum, which would count the bolus twice.
/// </summary>
public class CountedBolusDrawingDto
{
    /// <summary>The rate the pump gave, the scheduled basal and the extended bolus together.</summary>
    public double Rate { get; set; }
    public double ExtendedBolusRate { get; set; }
    public BasalDeliveryOrigin Origin { get; set; }
    public ChartColor FillColor { get; set; }
    public ChartColor StrokeColor { get; set; }

    /// <summary>The bolus, or <c>null</c> for a reader that may not see its record.</summary>
    public CountedByBolusDto? CountedByBolus { get; set; }
}

/// <summary>The bolus that counts an extended bolus in the basal. It can have started before the window drawn.</summary>
public class CountedByBolusDto
{
    /// <summary><see cref="BolusMarkerDto.TreatmentId"/> of the bolus.</summary>
    public string TreatmentId { get; set; } = "";
    public long Time { get; set; }
    public double Insulin { get; set; }
}

/// <summary>
/// Glucose data point projected from an <see cref="Entry"/> for chart rendering.
/// </summary>
public class GlucosePointDto
{
    public long Time { get; set; }
    public double Sgv { get; set; }
    public string? Direction { get; set; }
    public string? DataSource { get; set; }

    /// <summary>
    /// Whether the reading before this one in its stream is more than three of the stream's local
    /// cadences back, so the line starts here instead of joining it. False for a reading with no
    /// earlier reading to judge it by.
    /// </summary>
    public bool StartsRun { get; set; }

    /// <inheritdoc cref="SensorGlucose.OutsideSensorRange"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SensorRangeSide? OutsideSensorRange { get; set; }

    /// <inheritdoc cref="SensorGlucose.UnsmoothedBehindMgdl"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? UnsmoothedBehindMgdl { get; set; }

    /// <summary>The highest reading of <paramref name="series"/> in mg/dL; null when they hold none.</summary>
    internal static double? Highest(params IEnumerable<GlucosePointDto>[] series) =>
        series.SelectMany(s => s).Max(p => (double?)p.Sgv);
}

/// <summary>
/// Bolus marker projected from a <see cref="Treatment"/> for chart rendering.
/// </summary>
/// <seealso cref="BolusType"/>
public class BolusMarkerDto
{
    public long Time { get; set; }
    public double Insulin { get; set; }

    /// <summary>
    /// The treatment the record was uploaded as, or the id of the record when it has none. The bolus and the carbs of one
    /// uploaded meal share it, so it joins them. A record is read by <see cref="RecordId"/>.
    /// </summary>
    public string? TreatmentId { get; set; }

    /// <summary>The id of the record behind the marker, which the v4 endpoints read by.</summary>
    public Guid? RecordId { get; set; }

    public BolusType BolusType { get; set; }
    public bool IsOverride { get; set; }
    public string? DataSource { get; set; }

    /// <summary>
    /// Whether the basal series shows when the extended part of this bolus was given (<see cref="BasalPoint.Drawn"/>).
    /// </summary>
    public bool ExtendedPartInBasal { get; set; }
}

/// <summary>
/// Carbohydrate marker projected from a <see cref="Treatment"/> for chart rendering.
/// </summary>
public class CarbMarkerDto
{
    public long Time { get; set; }
    public double Carbs { get; set; }
    public string? Label { get; set; }

    /// <summary>Null when the patient's time zone is unknown.</summary>
    public MealPeriod? MealPeriod { get; set; }

    /// <inheritdoc cref="BolusMarkerDto.TreatmentId"/>
    public string? TreatmentId { get; set; }

    /// <inheritdoc cref="BolusMarkerDto.RecordId"/>
    public Guid? RecordId { get; set; }

    public bool IsOffset { get; set; }
    public string? DataSource { get; set; }
}

/// <summary>
/// Device event marker (site change, sensor start, etc.) for chart rendering.
/// </summary>
/// <seealso cref="DeviceEventType"/>
/// <seealso cref="ChartColor"/>
public class DeviceEventMarkerDto
{
    public long Time { get; set; }
    public DeviceEventType EventType { get; set; }
    public string? Notes { get; set; }

    /// <inheritdoc cref="BolusMarkerDto.TreatmentId"/>
    public string? TreatmentId { get; set; }

    /// <inheritdoc cref="BolusMarkerDto.RecordId"/>
    public Guid? RecordId { get; set; }

    public ChartColor Color { get; set; }

    /// <summary>What the event renews, from <see cref="V4.DeviceRenewals"/>, or null when it renews nothing.</summary>
    public LegacyConsumableKind? Renewal { get; set; }

    /// <inheritdoc cref="V4.DeviceEvent.IsInferred"/>
    public bool IsInferred { get; set; }
}

/// <summary>
/// Blood glucose check marker for chart rendering. Sourced from <see cref="Treatment"/> BG Check events.
/// </summary>
public class BgCheckMarkerDto
{
    public long Time { get; set; }
    public double Glucose { get; set; }
    public string? GlucoseType { get; set; }

    /// <inheritdoc cref="BolusMarkerDto.TreatmentId"/>
    public string? TreatmentId { get; set; }

    /// <inheritdoc cref="BolusMarkerDto.RecordId"/>
    public Guid? RecordId { get; set; }
}

/// <summary>
/// A note on the chart. Sourced from <see cref="V4.Note"/> records.
/// </summary>
public class ChartNoteDto
{
    /// <summary>The longest <see cref="Text"/>, before the marker of a cut.</summary>
    public const int TextLength = 280;

    public string Id { get; set; } = "";
    public long Time { get; set; }

    /// <summary>The start of the note, when it is longer than <see cref="TextLength"/>.</summary>
    public string Text { get; set; } = "";

    /// <inheritdoc cref="V4.Note.Author"/>
    public string? Author { get; set; }

    /// <summary>
    /// Whether the note gets a mark of its own. One that was entered with a dose, or with another record that the
    /// chart draws, is read in the details of that record.
    /// </summary>
    public bool StandsAlone { get; set; }
}

/// <summary>
/// Basal injection marker for chart rendering. Sourced from <see cref="V4.BasalInjection"/> records.
/// </summary>
public class BasalInjectionMarkerDto
{
    public string Id { get; set; } = "";
    public long Time { get; set; }
    public double Units { get; set; }
    public string? InsulinName { get; set; }
}

/// <summary>
/// System event marker for chart rendering. Sourced from <see cref="SystemEvent"/> records.
/// </summary>
/// <seealso cref="SystemEventType"/>
/// <seealso cref="SystemEventCategory"/>
/// <seealso cref="ChartColor"/>
public class SystemEventMarkerDto
{
    public string Id { get; set; } = "";
    public long Time { get; set; }
    public SystemEventType EventType { get; set; }
    public SystemEventCategory Category { get; set; }
    public string? Code { get; set; }
    public string? Description { get; set; }
    public ChartColor Color { get; set; }
}

/// <summary>
/// Discriminator for what a <see cref="ChartStateSpanDto"/> represents on the activity layer.
/// State spans and sleep sessions share the activity chart layer but come from different domain
/// sources; consumers branch on this to select icons and tooltip labels without parsing
/// <see cref="ChartStateSpanDto.State"/> strings.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChartSpanKind>))]
public enum ChartSpanKind
{
    /// <summary>
    /// A span projected from a <see cref="StateSpan"/> record. <see cref="ChartStateSpanDto.Category"/> is set.
    /// </summary>
    StateSpan,

    /// <summary>
    /// A span projected from a <see cref="SleepSession"/>. <see cref="ChartStateSpanDto.Category"/> is null.
    /// </summary>
    Sleep
}

/// <summary>
/// A temporary target for chart rendering, its bounds in mg/dL whatever unit it was uploaded in.
/// A single-value target has <see cref="Low"/> equal to <see cref="High"/>.
/// </summary>
public class ChartTemporaryTargetDto
{
    public string Id { get; set; } = "";
    public long StartMills { get; set; }
    public long? EndMills { get; set; }
    public double Low { get; set; }
    public double High { get; set; }

    /// <summary>The uploader's reason, such as "Eating Soon".</summary>
    public string? Reason { get; set; }
}

/// <summary>
/// State span DTO for chart rendering. Projected from <see cref="StateSpan"/> records or
/// <see cref="SleepSession"/> records that share the activity layer.
/// </summary>
/// <seealso cref="StateSpanCategory"/>
/// <seealso cref="ChartSpanKind"/>
/// <seealso cref="ChartColor"/>
public class ChartStateSpanDto
{
    public string Id { get; set; } = "";

    /// <summary>What this span represents. Sleep sessions use <see cref="ChartSpanKind.Sleep"/>.</summary>
    public ChartSpanKind Kind { get; set; }

    /// <summary>Source state-span category. Null when <see cref="Kind"/> is <see cref="ChartSpanKind.Sleep"/>.</summary>
    public StateSpanCategory? Category { get; set; }

    /// <summary>The state, or an override's own name where it was given one (<see cref="StateSpan.GivenName"/>).</summary>
    public string State { get; set; } = "";
    public long StartMills { get; set; }
    public long? EndMills { get; set; }
    public ChartColor Color { get; set; }
    public Dictionary<string, object>? Metadata { get; set; }

    /// <summary>The activation a <see cref="StateSpanCategory.Profile"/> stretch applies.</summary>
    public V4.ProfileActivationDto? ProfileActivation { get; set; }
}

/// <summary>
/// Basal delivery span with rate and origin for chart rendering.
/// </summary>
/// <seealso cref="BasalDeliveryOrigin"/>
/// <seealso cref="ChartColor"/>
public class BasalDeliverySpanDto
{
    public string Id { get; set; } = "";
    public long StartMills { get; set; }
    public long? EndMills { get; set; }
    public double Rate { get; set; }
    public BasalDeliveryOrigin Origin { get; set; }
    public string? Source { get; set; }
    public ChartColor FillColor { get; set; }
    public ChartColor StrokeColor { get; set; }

    /// <inheritdoc cref="CountedBolusDrawingDto"/>
    public CountedBolusDrawingDto? Drawn { get; set; }
}

/// <summary>
/// Tracker marker (consumable age, appointment) for chart rendering.
/// </summary>
/// <seealso cref="TrackerCategory"/>
/// <seealso cref="ChartColor"/>
public class TrackerMarkerDto
{
    public string Id { get; set; } = "";
    public string DefinitionId { get; set; } = "";
    public string Name { get; set; } = "";
    public TrackerCategory Category { get; set; }
    public long Time { get; set; }
    public string? Icon { get; set; }
    public ChartColor Color { get; set; }
}

/// <summary>
/// Heart rate data point for chart rendering.
/// </summary>
public class HeartRatePointDto
{
    public long Time { get; set; }
    public int Bpm { get; set; }
}

/// <summary>One fluid intake record on the chart.</summary>
public class FluidMarkerDto
{
    public long Time { get; set; }
    public decimal VolumeMl { get; set; }
    public string? DataSource { get; set; }
}

/// <summary>
/// Step count data point for chart rendering as a sized bubble.
/// </summary>
public class StepBubbleDto
{
    public long Time { get; set; }
    public int Steps { get; set; }
}

/// <summary>
/// What initiated the basal delivery rate.
/// Used by the chart system to color and categorize basal delivery spans.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<BasalDeliveryOrigin>))]
public enum BasalDeliveryOrigin
{
    /// <summary>
    /// Closed-loop algorithm adjusted (CamAPS, Control-IQ, Loop)
    /// </summary>
    Algorithm,

    /// <summary>
    /// Pump's programmed basal schedule
    /// </summary>
    Scheduled,

    /// <summary>
    /// User-initiated temporary rate
    /// </summary>
    Manual,

    /// <summary>
    /// An extended bolus delivered as a temp basal: the part above the schedule is bolus insulin
    /// </summary>
    ExtendedBolus,

    /// <summary>
    /// Delivery suspended (rate = 0)
    /// </summary>
    Suspended,

    /// <summary>
    /// Derived from profile when no pump data available
    /// </summary>
    Inferred,

    /// <summary>
    /// Neither the pump nor a basal schedule tells the delivered rate. A gap in a <see cref="BasalPoint"/> series, never
    /// the origin of a delivery.
    /// </summary>
    Unknown
}
