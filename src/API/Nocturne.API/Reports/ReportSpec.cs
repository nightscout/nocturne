using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Reports.Derived;
using System.Text.Json;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.API.Reports;

/// <summary>
/// A custom report: panels, each a chart of tracks of layers or one dataset shown another way. The normalised form of a spec;
/// <see cref="ReportSpecValidator"/> reads the JSON a member sends into it.
/// </summary>
[Description("A report: one or more panels, each a chart of tracks of layers, or one dataset as figures, a table or two periods.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportSpec
{
    public const int CurrentVersion = 1;
    public const int MaxPanels = 6;
    public const int MaxTracks = 4;
    public const int MaxLayers = 8;
    public const int MaxUnitsPerTrack = 2;

    /// <summary>The most dataset reads one report makes, counted after the run cache: a derived layer's sources count.</summary>
    public const int MaxReads = 16;
    public const int MaxTitleLength = 200;
    public const int MaxIdLength = 32;
    public const string IdPattern = "^[A-Za-z0-9_-]{1,32}$";
    public const int MaxGroupLength = 40;
    public const string GroupPattern = "^[A-Za-z0-9_-]{1,40}$";

    /// <summary>The largest spec, as UTF-8 JSON, a request may carry, its <see cref="Builder"/> apart.</summary>
    public const int MaxSpecBytes = 16 * 1024;

    /// <summary>The largest <see cref="Builder"/>, as UTF-8 JSON; a spec with both at their limits is 48 kB.</summary>
    public const int MaxBuilderBytes = 32 * 1024;

    internal const string TooLarge = "The report is too large. A report spec can be at most 16 kB.";

    /// <summary>
    /// Whether <paramref name="spec"/>, as its JSON text less its <c>builder</c>, is within <see cref="MaxSpecBytes"/>.
    /// The builder has a limit of its own (<see cref="MaxBuilderBytes"/>), which the validator checks.
    /// </summary>
    public static bool WithinLimit(System.Text.Json.JsonElement spec)
    {
        var bytes = System.Text.Encoding.UTF8.GetByteCount(spec.GetRawText());
        if (spec.ValueKind == System.Text.Json.JsonValueKind.Object && spec.TryGetProperty("builder", out var builder))
            bytes -= System.Text.Encoding.UTF8.GetByteCount(builder.GetRawText());
        return bytes <= MaxSpecBytes;
    }

    /// <summary>
    /// The longest range any dataset covers: a <c>rolling_figures</c> series. Each dataset may allow less
    /// (<see cref="IReportDataset.MaxRange"/>); most cover <see cref="V4ReadLimits.MaxAnalyticsSpanDays"/> days.
    /// </summary>
    public const int MaxRangeHours = RollingFiguresParameters.MaxRangeDays * 24;

    [Description("The spec format version. Send 1.")]
    [JsonRequired]
    public int Version { get; init; } = CurrentVersion;

    [Description("The report heading. Optional.")]
    [StringLength(MaxTitleLength)]
    public string? Title { get; init; }

    [Description("The time range of every panel that does not give its own. Optional; each dataset has a default.")]
    public ReportRange? Range { get; init; }

    [Description("The panels, top to bottom. 1 to 6.")]
    [JsonRequired]
    [Length(1, MaxPanels)]
    public IReadOnlyList<ReportPanelSpec> Panels { get; init; } = [];

    /// <summary>
    /// The state of the tool that built the report, so it reopens as it was left. Stored and returned as sent; the
    /// engine reads nothing in it, so it changes no read, result or image.
    /// </summary>
    [Description("The report builder's own state, returned as sent and read by nothing else. Optional.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportBuilderState? Builder { get; init; }
}

/// <summary>A report builder's state: which builder, its format version, and its state as it wrote it.</summary>
[Description("A report builder's state: 'kind' names the builder, 'version' its format, 'state' a JSON object it alone reads.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportBuilderState
{
    public const int MaxKindLength = 40;

    [JsonRequired]
    public string Kind { get; init; } = "";

    [JsonRequired]
    public int Version { get; init; }

    [JsonRequired]
    public JsonElement State { get; init; }
}

/// <summary>Either the last <see cref="Hours"/> hours, or <see cref="From"/> to <see cref="To"/>.</summary>
[Description("A time range: either 'hours' (the last N hours to now), or 'from' and 'to' together.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportRange
{
    [Description("The last N hours, to now. Do not send with 'from' or 'to'.")]
    [Range(1, ReportSpec.MaxRangeHours)]
    public int? Hours { get; init; }

    [Description("The start, an ISO 8601 date and time with an offset. Send with 'to'.")]
    public DateTimeOffset? From { get; init; }

    [Description("The end, an ISO 8601 date and time with an offset. Send with 'from'.")]
    public DateTimeOffset? To { get; init; }
}

[Description("One panel: a chart of tracks of layers, or one dataset as figures, a table or two periods side by side.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportPanelSpec
{
    [Description("A short identifier, unique in the report (letters, digits, '-' and '_'). Optional; p1, p2 ... when missing.")]
    [StringLength(ReportSpec.MaxIdLength)]
    [RegularExpression(ReportSpec.IdPattern)]
    public string? Id { get; init; }

    [Description("The panel heading. Optional.")]
    [StringLength(ReportSpec.MaxTitleLength)]
    public string? Title { get; init; }

    /// <summary>
    /// Names a set of panels that lay out together, such as small charts of one question. A set is a run of
    /// consecutive panels with the same group; the same group again after another panel starts a new set. Returned
    /// on the panel's result and read by nothing else, so it changes no read, cache key or audit row.
    /// </summary>
    [Description(
        "A short identifier (letters, digits, '-' and '_') that consecutive panels share to lay out as one set, such as "
        + "small charts side by side. Only a run of consecutive panels is a set. Optional.")]
    [StringLength(ReportSpec.MaxGroupLength)]
    [RegularExpression(ReportSpec.GroupPattern)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; init; }

    [Description("chart (tracks of layers), stat_tiles, table or comparison.")]
    [JsonRequired]
    public ReportPanelKind Kind { get; init; }

    [Description("This panel's time range, in place of the report's. Optional.")]
    public ReportRange? Range { get; init; }

    [Description(
        "chart only: the minutes each layer's rows are folded into on a time, minutes-from-event or time-of-day axis, by each "
        + "field's own aggregate; 0 for every row, not folded. Optional; each dataset's own spacing when missing.")]
    public int? Grid { get; init; }

    [Description(
        "chart only: the tracks, top to bottom. 1 to 4. Each track lies along one horizontal axis; tracks along different "
        + "axes may share a panel, and each run of consecutive tracks along one axis has its own.")]
    public IReadOnlyList<ReportTrackSpec>? Tracks { get; init; }

    [Description("stat_tiles, table and comparison only: the dataset to read, chosen by 'name', with that dataset's parameters.")]
    public ReportDatasetParameters? Dataset { get; init; }

    [Description("stat_tiles, table and comparison only: which fields to show.")]
    public ReportBindings? Bindings { get; init; }
}

/// <summary>The closed set of panel kinds the view draws.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportPanelKind>))]
internal enum ReportPanelKind
{
    /// <summary>Tracks of layers over one horizontal axis.</summary>
    [EnumMember(Value = "chart"), JsonStringEnumMemberName("chart")]
    Chart,

    [EnumMember(Value = "stat_tiles"), JsonStringEnumMemberName("stat_tiles")]
    StatTiles,

    [EnumMember(Value = "table"), JsonStringEnumMemberName("table")]
    Table,

    /// <summary>Two periods side by side: each one's time in range bar, then each figure's two values and the change.</summary>
    [EnumMember(Value = "comparison"), JsonStringEnumMemberName("comparison")]
    Comparison,
}

[Description(
    "One track of a chart panel: layers drawn over one horizontal axis, with up to two vertical axes. Layers along time and "
    + "along days share a track (each day covers the day from its midnight); other axes take a track each.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportTrackSpec
{
    public const double MinHeight = 0.25;
    public const double MaxHeight = 4;

    /// <summary>The height a track of state spans alone takes when it gives none.</summary>
    public const double LaneHeight = 0.3;

    [Description("A short identifier, unique in the panel. Optional; t1, t2 ... when missing.")]
    [StringLength(ReportSpec.MaxIdLength)]
    [RegularExpression(ReportSpec.IdPattern)]
    public string? Id { get; init; }

    [Description("The track's heading. Optional.")]
    [StringLength(ReportSpec.MaxTitleLength)]
    public string? Title { get; init; }

    [Description("The track's share of the panel's height, 0.25 to 4. Optional; 1, or 0.3 for a lane of state spans.")]
    [Range(MinHeight, MaxHeight)]
    public double? Height { get; init; }

    [Description("The layers, drawn in order. At least one; at most 8 in the panel.")]
    [JsonRequired]
    public IReadOnlyList<ReportLayerSpec> Layers { get; init; } = [];
}

[Description("One layer: a dataset, or a series derived from one or two sources, drawn as one mark.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportLayerSpec
{
    [Description("A short identifier, unique in the panel. Optional; l1, l2 ... when missing.")]
    [StringLength(ReportSpec.MaxIdLength)]
    [RegularExpression(ReportSpec.IdPattern)]
    public string? Id { get; init; }

    [Description("The layer's name in the legend. Optional; the dataset's and the field's names when missing.")]
    [StringLength(ReportSpec.MaxTitleLength)]
    public string? Title { get; init; }

    [Description("The dataset to read, chosen by 'name'. Send this or 'derived'.")]
    public ReportDatasetParameters? Dataset { get; init; }

    [Description("A series the API derives from one or two sources, chosen by 'op'. Send this or 'dataset'.")]
    public ReportDerivedSpec? Derived { get; init; }

    [Description("How the layer is drawn: line, area, band, bars, points, markers, spans or steps. Optional; the first the data allows.")]
    public ReportMark? Mark { get; init; }

    [Description("Which fields the mark draws. Optional; each dataset and mark has defaults.")]
    public ReportLayerBindings? Bindings { get; init; }

    [Description("This layer's range, in place of the panel's: on a time-of-day, minutes-from-event or day axis only. Optional.")]
    public ReportRange? Range { get; init; }

    /// <summary>What the layer lies along; set by the validator.</summary>
    [JsonIgnore]
    public ReportXKind XKind { get; init; }

    /// <summary>The unit of the layer's values on its vertical axis, null for none; set by the validator.</summary>
    [JsonIgnore]
    public string? Unit { get; init; }

    /// <summary>Whether the layer takes a vertical axis (markers and spans do not); set by the validator.</summary>
    [JsonIgnore]
    public bool HasAxis { get; init; }
}

[Description(
    "A layer's field bindings. line, area and points: 'x' and 'y' (fields in one unit); points also 'fit' (a line through them). "
    + "band: 'x', 'edges' (two fields, or four: outer low, inner low, inner high, outer high), optional 'y' (one middle line) "
    + "and 'series' (a category; one set of bands per value). bars: 'x', 'y', 'stacked', 'orientation'. markers: 'x' and 'y' "
    + "(marker fields). spans: 'start', 'end' and 'category'. steps: 'start', 'end', 'y' (fields in one unit) and optional "
    + "'reached' (a time drawn as a filled mark).")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportLayerBindings
{
    [Description("The field along the horizontal axis.")]
    public string? X { get; init; }

    [Description("The fields drawn, all in one unit.")]
    public IReadOnlyList<string>? Y { get; init; }

    [Description("band only: two or four edge fields, in the unit of 'y'.")]
    public IReadOnlyList<string>? Edges { get; init; }

    [Description("band and line only: a category field; one set per value.")]
    public string? Series { get; init; }

    [Description("points only: a field drawn as a line through the points.")]
    public string? Fit { get; init; }

    [Description("bars only: true to stack the 'y' fields.")]
    public bool? Stacked { get; init; }

    [Description("bars only: vertical (the default) or horizontal.")]
    public ReportBarOrientation? Orientation { get; init; }

    [Description("spans and steps only: the field where a span or a step starts.")]
    public string? Start { get; init; }

    [Description("spans and steps only: the field where a span or a step ends.")]
    public string? End { get; init; }

    [Description("spans only: the category field that names each span.")]
    public string? Category { get; init; }

    [Description("steps only: the time field where a step was reached, drawn as a filled mark with its date. Optional.")]
    public string? Reached { get; init; }
}

[Description("stat_tiles, table and comparison: 'columns', the fields to show, in order. Optional; every field the token can read.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportBindings
{
    [Description("The fields to show, in order. Default: every field the token can read.")]
    public IReadOnlyList<string>? Columns { get; init; }
}

/// <summary>Which way a bars layer's bars run.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportBarOrientation>))]
internal enum ReportBarOrientation
{
    [EnumMember(Value = "vertical"), JsonStringEnumMemberName("vertical")]
    Vertical,

    [EnumMember(Value = "horizontal"), JsonStringEnumMemberName("horizontal")]
    Horizontal,
}

/// <summary>The closed set of marks a layer is drawn as.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportMark>))]
internal enum ReportMark
{
    [EnumMember(Value = "line"), JsonStringEnumMemberName("line")]
    Line,

    /// <summary>A line with a fill to zero.</summary>
    [EnumMember(Value = "area"), JsonStringEnumMemberName("area")]
    Area,

    /// <summary>A shaded range between two edges, or two ranges between four, with an optional middle line.</summary>
    [EnumMember(Value = "band"), JsonStringEnumMemberName("band")]
    Band,

    [EnumMember(Value = "bars"), JsonStringEnumMemberName("bars")]
    Bars,

    [EnumMember(Value = "points"), JsonStringEnumMemberName("points")]
    Points,

    /// <summary>The dashboard's bolus, carb, BG check and injection glyphs at their amounts; no axis.</summary>
    [EnumMember(Value = "markers"), JsonStringEnumMemberName("markers")]
    Markers,

    /// <summary>State spans in a lane, each from its start to its end, named by its category; no axis.</summary>
    [EnumMember(Value = "spans"), JsonStringEnumMemberName("spans")]
    Spans,

    /// <summary>
    /// Each row's value held from its start to its end, drawn dashed, and a filled mark with its date where the row was
    /// reached: a person's goal steps.
    /// </summary>
    [EnumMember(Value = "steps"), JsonStringEnumMemberName("steps")]
    Steps,
}

/// <summary>What a chart track's horizontal axis holds; every layer on the track lies along it (<see cref="ReportAxes"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportXKind>))]
internal enum ReportXKind
{
    /// <summary>An instant, Unix milliseconds.</summary>
    [EnumMember(Value = "time"), JsonStringEnumMemberName("time")]
    Time,

    /// <summary>Minutes from an event's anchor.</summary>
    [EnumMember(Value = "offset"), JsonStringEnumMemberName("offset")]
    Offset,

    /// <summary>Minutes after local midnight.</summary>
    [EnumMember(Value = "time_of_day"), JsonStringEnumMemberName("time_of_day")]
    TimeOfDay,

    /// <summary>A local calendar day, its midnight in Unix milliseconds.</summary>
    [EnumMember(Value = "day"), JsonStringEnumMemberName("day")]
    Day,

    [EnumMember(Value = "category"), JsonStringEnumMemberName("category")]
    Category,

    /// <summary>A value of a scatter's first source, in its unit.</summary>
    [EnumMember(Value = "value"), JsonStringEnumMemberName("value")]
    Value,

    /// <summary>Minutes one source is shifted against the other.</summary>
    [EnumMember(Value = "lag"), JsonStringEnumMemberName("lag")]
    Lag,
}

/// <summary>
/// Which layers may share a track. Each track of a chart has one horizontal axis; the tracks of a panel may lie along
/// different axes, and each run of consecutive tracks along one axis draws its own. A day is the local midnight that
/// starts it, an instant on the time axis, so layers along days and along time share a track, and it lies along time:
/// each day's row covers the day from that midnight. A chart over categories draws as a list of bars, not over an axis,
/// so it takes a panel of its own.
/// </summary>
internal static class ReportAxes
{
    /// <summary>Whether layers along <paramref name="a"/> and <paramref name="b"/> may share a track.</summary>
    public static bool Share(ReportXKind a, ReportXKind b) => a == b || (Calendar(a) && Calendar(b));

    /// <summary>The axis a track of layers along <paramref name="kinds"/> lies along, each pair of which <see cref="Share"/>.</summary>
    public static ReportXKind Of(IEnumerable<ReportXKind> kinds)
    {
        var distinct = kinds.Distinct().ToList();
        return distinct.Count == 1 ? distinct[0] : ReportXKind.Time;
    }

    public static ReportXKind Of(ReportTrackSpec track) => Of(track.Layers.Select(l => l.XKind));

    private static bool Calendar(ReportXKind kind) => kind is ReportXKind.Time or ReportXKind.Day;
}

/// <summary>
/// A dataset and its parameters. The <c>name</c> discriminator selects the dataset; each
/// registered <see cref="IReportDataset"/> names its parameter type here, and
/// <c>ReportSpecSchemaTests</c> holds the two lists equal.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "name")]
[JsonDerivedType(typeof(GlucoseSeriesParameters), GlucoseSeriesParameters.Name)]
[JsonDerivedType(typeof(GlucoseStatisticsParameters), GlucoseStatisticsParameters.Name)]
[JsonDerivedType(typeof(EventResponseParameters), EventResponseParameters.Name)]
[JsonDerivedType(typeof(EventOutcomesParameters), EventOutcomesParameters.Name)]
[JsonDerivedType(typeof(EventOutcomeSpreadParameters), EventOutcomeSpreadParameters.Name)]
[JsonDerivedType(typeof(EventOccurrenceParameters), EventOccurrenceParameters.Name)]
[JsonDerivedType(typeof(SettingsEvidenceParameters), SettingsEvidenceParameters.Name)]
[JsonDerivedType(typeof(DailyProfileParameters), DailyProfileParameters.Name)]
[JsonDerivedType(typeof(GlucoseDistributionByHourParameters), GlucoseDistributionByHourParameters.Name)]
[JsonDerivedType(typeof(TreatmentsParameters), TreatmentsParameters.Name)]
[JsonDerivedType(typeof(BasalDeliveryParameters), BasalDeliveryParameters.Name)]
[JsonDerivedType(typeof(DeviceStatusParameters), DeviceStatusParameters.Name)]
[JsonDerivedType(typeof(GlucoseDistributionParameters), GlucoseDistributionParameters.Name)]
[JsonDerivedType(typeof(DailySummaryParameters), DailySummaryParameters.Name)]
[JsonDerivedType(typeof(HeartRateParameters), HeartRateParameters.Name)]
[JsonDerivedType(typeof(StepsParameters), StepsParameters.Name)]
[JsonDerivedType(typeof(SleepParameters), SleepParameters.Name)]
[JsonDerivedType(typeof(PeriodComparisonParameters), PeriodComparisonParameters.Name)]
[JsonDerivedType(typeof(StateSpansParameters), StateSpansParameters.Name)]
[JsonDerivedType(typeof(DeviceEventsParameters), DeviceEventsParameters.Name)]
[JsonDerivedType(typeof(SystemEventsParameters), SystemEventsParameters.Name)]
[JsonDerivedType(typeof(TrackersParameters), TrackersParameters.Name)]
[JsonDerivedType(typeof(CurrentStatusParameters), CurrentStatusParameters.Name)]
[JsonDerivedType(typeof(SleepStagesParameters), SleepStagesParameters.Name)]
[JsonDerivedType(typeof(SleepNightsParameters), SleepNightsParameters.Name)]
[JsonDerivedType(typeof(SleepBiometricsParameters), SleepBiometricsParameters.Name)]
[JsonDerivedType(typeof(LabHbA1cParameters), LabHbA1cParameters.Name)]
[JsonDerivedType(typeof(BodyWeightParameters), BodyWeightParameters.Name)]
[JsonDerivedType(typeof(AlertExcursionsParameters), AlertExcursionsParameters.Name)]
[JsonDerivedType(typeof(AlertInstancesParameters), AlertInstancesParameters.Name)]
[JsonDerivedType(typeof(DndWindowsParameters), DndWindowsParameters.Name)]
[JsonDerivedType(typeof(SensorDetailParameters), SensorDetailParameters.Name)]
[JsonDerivedType(typeof(MeterGlucoseParameters), MeterGlucoseParameters.Name)]
[JsonDerivedType(typeof(CompressionLowsParameters), CompressionLowsParameters.Name)]
[JsonDerivedType(typeof(GlucoseEpisodesParameters), GlucoseEpisodesParameters.Name)]
[JsonDerivedType(typeof(GoalsParameters), GoalsParameters.Name)]
[JsonDerivedType(typeof(RollingFiguresParameters), RollingFiguresParameters.Name)]
internal abstract record ReportDatasetParameters
{
    [JsonIgnore]
    public abstract string DatasetName { get; }
}

[Description(
    "glucose_series: glucose readings over time, with the target range and, where the token allows, "
    + "insulin on board, carbs on board and the basal rate at each reading.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GlucoseSeriesParameters : ReportDatasetParameters
{
    public const string Name = "glucose_series";

    [JsonIgnore]
    public override string DatasetName => Name;
}

/// <summary>A treatment marker the dashboard chart draws, which a markers layer draws.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportMarkerKind>))]
internal enum ReportMarkerKind
{
    [EnumMember(Value = "bolus"), JsonStringEnumMemberName("bolus")]
    Bolus,

    [EnumMember(Value = "carbs"), JsonStringEnumMemberName("carbs")]
    Carbs,

    [EnumMember(Value = "bg_check"), JsonStringEnumMemberName("bg_check")]
    BgCheck,

    [EnumMember(Value = "basal_injection"), JsonStringEnumMemberName("basal_injection")]
    BasalInjection,
}

[Description(
    "glucose_statistics: one row of glucose statistics over the range: time in range, below and above, "
    + "mean, GMI, CV, SD and the number of readings.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GlucoseStatisticsParameters : ReportDatasetParameters
{
    public const string Name = "glucose_statistics";

    [JsonIgnore]
    public override string DatasetName => Name;
}
