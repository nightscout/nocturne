using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.ChartData;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports;

/// <summary>What a field holds, which decides where a mark may bind it and what the axis along it is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportFieldKind>))]
internal enum ReportFieldKind
{
    [EnumMember(Value = "time"), JsonStringEnumMemberName("time")]
    Time,

    [EnumMember(Value = "number"), JsonStringEnumMemberName("number")]
    Number,

    [EnumMember(Value = "category"), JsonStringEnumMemberName("category")]
    Category,

    [EnumMember(Value = "percent"), JsonStringEnumMemberName("percent")]
    Percent,

    /// <summary>Minutes from an event's anchor, negative before it.</summary>
    [EnumMember(Value = "offset"), JsonStringEnumMemberName("offset")]
    Offset,

    /// <summary>Minutes after local midnight.</summary>
    [EnumMember(Value = "time_of_day"), JsonStringEnumMemberName("time_of_day")]
    TimeOfDay,

    /// <summary>A local calendar day: its midnight, Unix milliseconds.</summary>
    [EnumMember(Value = "day"), JsonStringEnumMemberName("day")]
    Day,

    /// <summary>A value of a scatter's first source, along its horizontal axis.</summary>
    [EnumMember(Value = "value"), JsonStringEnumMemberName("value")]
    Value,

    /// <summary>Minutes one source is shifted against another.</summary>
    [EnumMember(Value = "lag"), JsonStringEnumMemberName("lag")]
    Lag,
}

/// <summary>How a field's values in one slot of a panel's grid fold into one.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportAggregate>))]
internal enum ReportAggregate
{
    /// <summary>Amounts given in the slot: a bolus, carbs, an injection.</summary>
    [EnumMember(Value = "sum"), JsonStringEnumMemberName("sum")]
    Sum,

    /// <summary>A value that holds until the next one: a basal rate, a reservoir, a battery. Carried into a slot with none.</summary>
    [EnumMember(Value = "last"), JsonStringEnumMemberName("last")]
    Last,

    /// <summary>Samples of a level: glucose, insulin on board.</summary>
    [EnumMember(Value = "mean"), JsonStringEnumMemberName("mean")]
    Mean,

    [EnumMember(Value = "max"), JsonStringEnumMemberName("max")]
    Max,

    /// <summary>The lowest value in the slot: a range's low edge.</summary>
    [EnumMember(Value = "min"), JsonStringEnumMemberName("min")]
    Min,
}

/// <summary>One field of a dataset's rows, as the catalogue and the result describe it.</summary>
/// <param name="Name">The key in each row.</param>
/// <param name="Label">The words the view prints for it.</param>
/// <param name="Kind">What it holds.</param>
/// <param name="Unit">
/// Its unit as printed, null for none. <c>glucose</c> stands for the tenant's display unit until
/// <see cref="ResolveUnit"/>, and so does a leading <c>glucose/</c> (<c>glucose/U</c> for an ISF);
/// <c>a1c</c> stands for the caller's HbA1c unit, percent or mmol/mol, until a resolve that knows it: the validator
/// does not, so a validated layer keeps the token and the run writes it out (<see cref="ReportA1c.Shown"/>).
/// </param>
/// <param name="Description">What it is.</param>
/// <param name="Scope">The read scope it needs beyond the dataset's own, or null.</param>
/// <param name="Color">The theme colour a line of it is drawn in.</param>
/// <param name="GlucoseScale">Drawn on the glucose scale and coloured by the glucose thresholds.</param>
/// <param name="Marker">The dashboard glyph a markers layer draws at each value.</param>
/// <param name="Step">The value holds until the next row, so a line of it is drawn as steps.</param>
/// <param name="WordField">
/// The key a row carries a word under when the word is shown in place of this field's number: LOW or HIGH for one that
/// stands in for a reading past the sensor's range (<see cref="SensorRangeSide"/>). The runner sends it in the rows
/// with the field. It is no field of its own.
/// </param>
/// <param name="Companion">
/// Sent with every row of the panel, bound or not: a row's sentence, or the cohort and range a band
/// row belongs to, which the view needs to colour and name what it draws.
/// </param>
/// <param name="ColorField">
/// The field each row carries its theme colour in, for a bar or a span of this category; the runner
/// sends it with the field, so the colour is the data's, never the view's.
/// </param>
/// <param name="RunField">
/// The <see cref="Companion"/> field that says <c>yes</c> in each row a run of this field's values starts at
/// (<see cref="StartsRunField"/>), so a line of it breaks before the row. Only a chart layer that draws such a
/// field is sent it.
/// </param>
/// <param name="Aggregate">How the field folds onto a panel's grid; null for a field that cannot be folded.</param>
/// <param name="Setting">
/// Why the field is not data a derived layer may take (<see cref="ReportSetting"/>): it is drawn as it is, and no
/// derived figure compares the data with the settings or rebuilds them.
/// </param>
internal sealed record ReportField(
    string Name,
    string Label,
    ReportFieldKind Kind,
    string? Unit,
    string Description,
    string? Scope = null,
    ChartColor? Color = null,
    bool GlucoseScale = false,
    ReportMarkerKind? Marker = null,
    bool Step = false,
    string? ColorField = null,
    string? WordField = null,
    string? RunField = null,
    bool Companion = false,
    ReportAggregate? Aggregate = null,
    ReportSetting Setting = ReportSetting.None)
{
    public const string GlucoseUnit = "glucose";

    /// <summary>The unit of an HbA1c field: the caller's HbA1c unit (<see cref="ReportDatasetRequest.A1cMmolMol"/>).</summary>
    public const string A1cUnit = "a1c";
    public const string GlucoseRateUnit = GlucoseUnit + "/min";

    /// <summary>The <see cref="WordField"/> of a glucose reading.</summary>
    public const string SensorRangeWord = "sensorRange";

    /// <summary>The <see cref="WordField"/> of <paramref name="field"/> in a row that holds several glucose figures.</summary>
    public static string SensorRangeWordOf(string field) => field + "SensorRange";

    /// <summary>
    /// A row field holding one sentence the API wrote about the row; a <see cref="Companion"/> field.
    /// </summary>
    public const string SentenceField = "sentence";

    /// <summary>A row field that says, as <c>yes</c>, that the algorithm gave the row's bolus; a markers layer draws it outlined.</summary>
    public const string AutomaticField = "automatic";

    /// <summary>A row field that says, as <c>yes</c>, that readings are missing before the row's one.</summary>
    public const string StartsRunField = "startsRun";

    /// <summary>
    /// On a layer result: the texture the field is drawn with, because an earlier series on its track has its colour
    /// and its mark (<see cref="ReportSpecRunner.Texture"/>); null to draw it plain.
    /// </summary>
    public string? Texture { get; init; }

    /// <summary>
    /// On a result: the highest of the field's values that a chart's axis reaches to, where a higher one would flatten
    /// the chart and is cut at the edge (<see cref="ReportDatasetOutput.AxisMaxima"/>). Null when every value sets the
    /// axis.
    /// </summary>
    public double? AxisMax { get; init; }

    /// <summary>
    /// Whether a flag rule may judge the field, and how; null for a field that is not one number per person in the
    /// dataset's stat tiles row. Set on the field in <see cref="IReportDataset.FieldsFor"/> of
    /// <see cref="ReportPanelKind.StatTiles"/>, which is where the catalogue and the evaluator look for it.
    /// </summary>
    public ReportFlagFact? FlagFact { get; init; }

    /// <summary>
    /// A figures or table panel shows the field only when it names it: the field is not among the columns a panel gets
    /// when it names none, nor among those the catalogue lists for a kind of panel.
    /// </summary>
    public bool OnRequest { get; init; }

    /// <summary>
    /// A row without the field says that its value is not known from there, so the last value before it is not held
    /// past it. Without this, such a row says nothing about a <see cref="Step"/> field.
    /// </summary>
    public bool NullEnds { get; init; }

    public bool IsNumber => Kind is ReportFieldKind.Number or ReportFieldKind.Percent;

    /// <summary>The horizontal axis a field of this kind lays a chart along, or null for a value field.</summary>
    public ReportXKind? AxisKind => Kind switch
    {
        ReportFieldKind.Time => ReportXKind.Time,
        ReportFieldKind.Offset => ReportXKind.Offset,
        ReportFieldKind.TimeOfDay => ReportXKind.TimeOfDay,
        ReportFieldKind.Day => ReportXKind.Day,
        ReportFieldKind.Category => ReportXKind.Category,
        ReportFieldKind.Value => ReportXKind.Value,
        ReportFieldKind.Lag => ReportXKind.Lag,
        _ => null,
    };

    /// <summary>Whether the field's values are glucose, or glucose per something, so written in the display unit.</summary>
    public bool InGlucoseUnit => Unit is not null && (Unit == GlucoseUnit || Unit.StartsWith(GlucoseUnit + "/", StringComparison.Ordinal));

    /// <summary>What the field's values measure in glucose, read off the unit before <see cref="ResolveUnit"/> replaces it.</summary>
    public FlagFactGlucose Glucose => Unit switch
    {
        GlucoseUnit => FlagFactGlucose.Level,
        GlucoseRateUnit => FlagFactGlucose.RatePerMinute,
        _ => FlagFactGlucose.None,
    };

    public ReportField ResolveUnit(bool useMmol, bool? a1cMmolMol = null) =>
        InGlucoseUnit ? this with { Unit = (useMmol ? "mmol/L" : "mg/dL") + Unit![GlucoseUnit.Length..] }
        : Unit == A1cUnit && a1cMmolMol is { } mmolMol ? this with { Unit = ReportA1c.Unit(mmolMol) }
        : this;
}

/// <summary>How fresh a flag fact is read: over a range and kept for a while, or as it is now on every read.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportFlagFactKind>))]
internal enum ReportFlagFactKind
{
    /// <summary>A figure over the last N days, kept per person, fact and range for up to fifteen minutes.</summary>
    [EnumMember(Value = "period"), JsonStringEnumMemberName("period")]
    Period,

    /// <summary>A value as it is now, read on every judgement; it takes no range.</summary>
    [EnumMember(Value = "live"), JsonStringEnumMemberName("live")]
    Live,
}

/// <summary>The glucose band a time figure is the share of the time of.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FlagFactBandKind>))]
public enum FlagFactBandKind
{
    /// <summary>Below the very low limit.</summary>
    [EnumMember(Value = "veryLow"), JsonStringEnumMemberName("veryLow")]
    VeryLow,

    /// <summary>Below the target range, very low included.</summary>
    [EnumMember(Value = "below"), JsonStringEnumMemberName("below")]
    Below,

    /// <summary>In the target range.</summary>
    [EnumMember(Value = "inRange"), JsonStringEnumMemberName("inRange")]
    InRange,

    /// <summary>Above the target range, very high included.</summary>
    [EnumMember(Value = "above"), JsonStringEnumMemberName("above")]
    Above,

    /// <summary>Above the very high limit.</summary>
    [EnumMember(Value = "veryHigh"), JsonStringEnumMemberName("veryHigh")]
    VeryHigh,
}

/// <summary>The target range a glucose time figure is measured against.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportRangeFamily>))]
internal enum ReportRangeFamily
{
    /// <summary>Not a figure against a target range.</summary>
    [EnumMember(Value = "none"), JsonStringEnumMemberName("none")]
    None,

    /// <summary>The consensus target range, one range for everyone.</summary>
    [EnumMember(Value = "consensus"), JsonStringEnumMemberName("consensus")]
    Consensus,

    /// <summary>The person's own target range, whose bound the judgement states.</summary>
    [EnumMember(Value = "own"), JsonStringEnumMemberName("own")]
    Own,
}

/// <summary>What makes a field a flag fact.</summary>
/// <param name="Kind">Whether it is judged over a range of days (period) or as it is now (live).</param>
/// <param name="Range">The target range the figure is measured against, if any.</param>
/// <param name="CoverageField">
/// The field of the same row that says how much of the range the data covers, as a percent; a judgement below
/// <see cref="Core.Models.DataSufficiencyAssessment.MinimumCompleteness"/> of it says there was too little data.
/// Null for a fact with no coverage.
/// </param>
internal sealed record ReportFlagFact(ReportFlagFactKind Kind, ReportRangeFamily Range, string? CoverageField)
{
    public bool OwnRange => Range == ReportRangeFamily.Own;

    /// <summary>For a time-in-band figure, the band whose share of the time it is; null for any other fact.</summary>
    public CustomReportFlagFactBand? Band { get; init; }

    /// <summary>
    /// The fields of the same row that hold the range the figure was measured against, which its judgement states;
    /// null for a fact whose judgement states no bound.
    /// </summary>
    public ReportFlagBoundFields? BoundFields { get; init; }

    /// <summary>
    /// The fields of the same row that hold the consensus target range the figure was measured against, which differs
    /// per person (<see cref="Core.Models.TargetGroups"/>); null for a fact whose range is not one.
    /// </summary>
    public ReportFlagRangeFields? RangeFields { get; init; }

    public static readonly ReportFlagFact Live = new(ReportFlagFactKind.Live, ReportRangeFamily.None, null);

    public static readonly ReportFlagFact Period = new(ReportFlagFactKind.Period, ReportRangeFamily.None, null);
}

/// <summary>The row fields a flag fact's bound is read from (<see cref="ReportFlagFact.BoundFields"/>).</summary>
/// <param name="Low">The field holding the low edge.</param>
/// <param name="High">The field holding the high edge.</param>
/// <param name="Varies">The field that is <c>yes</c> when the range changes over the day.</param>
internal sealed record ReportFlagBoundFields(string Low, string High, string Varies);

/// <summary>The row fields a flag fact's consensus range is read from (<see cref="ReportFlagFact.RangeFields"/>).</summary>
internal sealed record ReportFlagRangeFields(string Low, string High);

/// <summary>
/// A dataset the report spec may name. Datasets are stateless singletons; a run gets the
/// request's services through <see cref="ReportDatasetRequest"/>, so it reads under the request's
/// tenant, credential and read context. Every non-abstract one in this assembly is registered
/// (<see cref="ReportServiceExtensions.AddCustomReports"/>); each derives <see cref="ReportDataset{TParameters}"/>.
/// </summary>
internal interface IReportDataset
{
    string Name { get; }

    /// <summary>The dataset's name in words, as the report builder lists it.</summary>
    string Label { get; }

    /// <summary>One line that says what the dataset holds.</summary>
    string Description { get; }

    /// <summary>The <see cref="ReportDatasetParameters"/> subtype its <c>dataset</c> object binds to.</summary>
    Type ParametersType { get; }

    /// <summary>The read scope without which the dataset is not read at all.</summary>
    string RequiredScope { get; }

    IReadOnlyList<ReportField> Fields { get; }

    /// <summary>The kinds of panel other than a chart that may show it, in the order the builder offers them.</summary>
    IReadOnlyList<ReportPanelKind> PanelKinds { get; }

    /// <summary>The marks a chart layer of it may be drawn as, the default first; none for a dataset no chart draws.</summary>
    IReadOnlyList<ReportMark> Marks { get; }

    /// <summary>The fields a panel of <paramref name="kind"/> may bind; a dataset whose rows differ by kind narrows them.</summary>
    IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) => Fields;

    /// <summary>The bindings a layer drawn as <paramref name="mark"/> gets when it sends none, or null for the mark's own defaults.</summary>
    ReportLayerBindings? DefaultBindings(ReportMark mark) => null;

    /// <summary>The bindings a layer of <paramref name="parameters"/> drawn as <paramref name="mark"/> gets when it sends none.</summary>
    ReportLayerBindings? DefaultBindings(ReportMark mark, ReportDatasetParameters parameters) => DefaultBindings(mark);

    /// <summary>The range a panel gets when neither it nor the report gives one.</summary>
    TimeSpan DefaultRange { get; }

    /// <summary>The longest range one read of this dataset may cover.</summary>
    TimeSpan MaxRange { get; }

    /// <summary>The groups the rows of a query come in (event groups); a derived source reads one.</summary>
    int SeriesCount(ReportDatasetParameters parameters) => 1;

    /// <summary>The row field holding a row's group number, for a dataset whose rows come in groups.</summary>
    string? SeriesField => null;

    /// <summary>The parameter that lists the groups, one item each, for a dataset with <see cref="SeriesField"/>.</summary>
    string? SeriesParameter => null;

    /// <summary>
    /// What a read of this dataset reads differently by, beyond its query, as a key part (<see cref="ReportReadShape"/>).
    /// Null for a dataset that reads the same rows for every shape, so its layers and sources share one read.
    /// </summary>
    string? ReadVariant(ReportReadShape shape) => null;

    /// <summary>
    /// How a figures or table panel showing <paramref name="columns"/> reads it: <see cref="ReportReadShape.Panel"/>, or
    /// for a dataset that reads some fields only when they are shown, those fields (<see cref="ReportDatasetRequest.Fields"/>).
    /// </summary>
    ReportReadShape PanelShape(IReadOnlyList<string> columns) => ReportReadShape.Panel;

    /// <summary>
    /// A chart layer of it that a grid folds reads every row (<see cref="ReportDatasetRequest.Whole"/>): its point
    /// budget keeps one sampled row of each interval, and a slot's mean of the sampled rows would be of one of them.
    /// </summary>
    bool FoldsWhole => false;

    /// <summary>
    /// The key of a costly read several datasets share, or null: reads with one shared key over one range
    /// compute once, and the read cap counts them once (<see cref="Datasets.EventResponseDataset.SharedReadKey"/>).
    /// </summary>
    string? SharedRead(ReportDatasetParameters parameters) => null;

    /// <summary>
    /// The fields the rows' sentence companion (<see cref="ReportField.SentenceField"/>) is about
    /// (<see cref="ReportAbout"/>); a chart layer carries it only when it draws them. Null for a sentence about the whole row.
    /// </summary>
    IReadOnlyList<string>? RowSentenceAbout => null;

    /// <summary>
    /// What a layer of <paramref name="parameters"/> draws, in words, where that is narrower than <see cref="Label"/>: the
    /// kinds of span asked for that a caller holding <paramref name="granted"/> reads. A layer or panel the spec gives no
    /// title is named by it. Null for the label.
    /// </summary>
    string? LayerTitle(ReportDatasetParameters parameters, IReadOnlySet<string> granted) => null;

    /// <summary>The rows of group <paramref name="series"/>, from 1, that a derived source reads.</summary>
    IEnumerable<IReadOnlyDictionary<string, object?>> SeriesRows(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int series) => rows;

    /// <summary>The most reads of this dataset one report may make, for a dataset whose read costs more than one.</summary>
    int MaxPanelsPerReport => ReportSpec.MaxReads;

    /// <summary>The most rows one series of this dataset carries; longer ranges are downsampled.</summary>
    int PointBudget { get; }

    /// <summary>Errors in the parameters, as messages naming the parameter.</summary>
    IEnumerable<(string Field, string Message)> Validate(ReportDatasetParameters parameters);

    /// <summary>
    /// Errors in a chart layer's parameters that depend on its <paramref name="mark"/> and on the bindings it sends
    /// (<paramref name="sentBindings"/>, by key), by the parameter they name. Checked before the bindings are read.
    /// </summary>
    IEnumerable<(string Field, string Message)> ValidateLayer(ReportDatasetParameters parameters, ReportMark mark, IReadOnlySet<string> sentBindings) => [];

    /// <summary>
    /// Whether <see cref="ValidateLayer"/> refuses a layer drawn as <paramref name="mark"/> that names no parameter and sends
    /// no bindings.
    /// </summary>
    bool RefusesLayerWithoutParameters(ReportMark mark) => false;

    /// <summary>Errors in a chart layer's bindings that only the dataset knows of, by the binding they name.</summary>
    IEnumerable<(string Field, string Message)> ValidateBindings(ReportLayerBindings bindings) => [];

    /// <summary>Errors in a chart layer's bindings that depend on the layer's <paramref name="parameters"/>.</summary>
    IEnumerable<(string Field, string Message)> ValidateBindings(ReportLayerBindings bindings, ReportDatasetParameters parameters) =>
        ValidateBindings(bindings);

    Task<ReportDatasetOutput> RunAsync(ReportDatasetRequest request, CancellationToken cancellationToken);
}

/// <summary>One read of a dataset, for a panel or a layer.</summary>
/// <param name="Parameters">The dataset's query, as the spec gives it.</param>
/// <param name="Kind">The kind of panel the rows are for; a chart's layers and sources read as <see cref="ReportPanelKind.Chart"/>.</param>
/// <param name="From">The start of the range, already cut to the last 24 hours for a history-clamped caller.</param>
/// <param name="To">The end of the range.</param>
/// <param name="UseMmol">Whether glucose values are given in mmol/L rather than mg/dL.</param>
/// <param name="GrantedScopes">The caller's scopes, which decide the fields the read may fill.</param>
/// <param name="Services">The scope the dataset takes its services from, whose database context is the caller's.</param>
/// <param name="ReadLog">Where the dataset records what it read, for the read audit.</param>
/// <param name="HistoryClamped">Whether the caller reads only the last 24 hours.</param>
/// <param name="RunCache">The reads the run shares between its panels; null outside a run.</param>
/// <param name="Now">The instant the runner resolved <see cref="From"/> and <see cref="To"/> against; null outside a run.</param>
/// <param name="X">The field a chart layer lays along, for a dataset whose rows take the shape they are drawn in.</param>
/// <param name="Zone">The time zone days are cut in and times are written in. When it is null, words use UTC and a dataset that cuts days resolves the tenant's own zone.</param>
/// <param name="Fields">The fields the read is for, so a dataset can skip work no one draws; null when none are named.</param>
/// <param name="Whole">Whether to read every row, for a derived source, rather than thin the rows to a point budget.</param>
/// <param name="Hour12">Whether the tenant reads a 12-hour clock, for times written in words; null when it chose none.</param>
/// <param name="Region">The reader's region format, for the order dates are written in (<see cref="ReportClock"/>); null for none.</param>
/// <param name="A1cMmolMol">Whether the caller reads HbA1c in mmol/mol (IFCC) rather than percent (NGSP).</param>
internal sealed record ReportDatasetRequest(
    ReportDatasetParameters Parameters,
    ReportPanelKind Kind,
    DateTimeOffset From,
    DateTimeOffset To,
    bool UseMmol,
    IReadOnlySet<string> GrantedScopes,
    IServiceProvider Services,
    ReportReadLog ReadLog,
    bool HistoryClamped = false,
    Datasets.ReportRunCache? RunCache = null,
    DateTimeOffset? Now = null,
    string? X = null,
    TimeZoneInfo? Zone = null,
    IReadOnlyList<string>? Fields = null,
    bool Whole = false,
    bool? Hour12 = null,
    string? Region = null,
    bool A1cMmolMol = false)
{
    /// <summary>
    /// The most rows a <see cref="Whole"/> read of a dense series keeps, so a run holds a bounded number however long
    /// the range: a minute series over 90 days is about 130,000 rows. A read cut here says so in its cut note.
    /// </summary>
    public const int MaxWholeRows = 50_000;

    public bool HasScope(string scope) => Scope.Satisfies(GrantedScopes, scope);

    /// <summary>How the dates and times this read writes in words are written.</summary>
    public ReportClock Clock => new(Zone, Hour12, Region);

    /// <summary>The run's shared reads; a request made outside a run gets its own.</summary>
    public Datasets.ReportRunCache Cache { get; } = RunCache ?? new Datasets.ReportRunCache();
}

/// <summary>
/// How a chart layer or a derived source reads a dataset beyond its query: the bound fields a layer draws
/// (<see cref="ReportDatasetRequest.Fields"/>) and a derived source's read of every row
/// (<see cref="ReportDatasetRequest.Whole"/>). The runner keys its reads and the validator counts them by it.
/// </summary>
internal sealed record ReportReadShape(IReadOnlyList<string>? Fields = null, bool Whole = false)
{
    public static readonly ReportReadShape Panel = new();
}

/// <summary>Why a field is not data a derived layer may take as a source.</summary>
internal enum ReportSetting
{
    /// <summary>Data: a derived layer may take it.</summary>
    None,

    /// <summary>A value of the profile's settings: a scheduled basal, a profile ISF or carb ratio, a target.</summary>
    Profile,

    /// <summary>Worked out against the profile's scheduled basal, so a derived layer of it with the delivered basal rebuilds the schedule.</summary>
    ProfileRelative,

    /// <summary>A fixed limit the reports draw (the clinical consensus range), the same for everyone: not data.</summary>
    FixedLimit,
}

/// <summary>A dataset's rows over the whole catalogue, before the runner picks the bound fields.</summary>
internal sealed record ReportDatasetOutput
{
    public required IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows { get; init; }

    /// <summary>The panel's full text: every figure the panel read, in sentences.</summary>
    public required string Summary { get; init; }

    /// <summary>Fields left out because the token lacks their scope.</summary>
    public IReadOnlyList<ReportOmittedField> Omitted { get; init; } = [];

    public ReportResolution? Resolution { get; init; }

    /// <summary>The glucose cut-points in the display unit, for a dataset with glucose fields.</summary>
    public ReportThresholds? Thresholds { get; init; }

    /// <summary>The range the dataset read, where it differs from the one asked for: whole local days, say.</summary>
    public ReportWindow? Window { get; init; }

    /// <inheritdoc cref="ReportPanelResult.Periods"/>
    public IReadOnlyList<ReportWindow>? Periods { get; init; }

    /// <summary>Every cohort the panel asked for, in order, with its label, shown or not.</summary>
    public IReadOnlyList<ReportCohort> Cohorts { get; init; } = [];

    /// <summary>At most <see cref="ReportFacts.Max"/> figures the view prints under the panel, label above value.</summary>
    public IReadOnlyList<ReportFact> Facts { get; init; } = [];

    /// <summary>The one sentence the view prints under the facts; the summary carries every detail.</summary>
    public string? Sentence { get; init; }

    /// <summary>
    /// The fields <see cref="Sentence"/> is about (<see cref="ReportAbout"/>): a chart layer prints it only when it draws them all.
    /// Null for a sentence about the whole dataset; empty for one about a table's rows, which no chart prints.
    /// </summary>
    public IReadOnlyList<string>? SentenceAbout { get; init; }

    /// <summary>Sentences a chart layer prints in place of <see cref="Sentence"/> when it does not draw its fields, the first that fits.</summary>
    public IReadOnlyList<ReportSentence> OtherSentences { get; init; } = [];

    /// <summary>
    /// <see cref="Sentence"/> sets the data against the profile's settings: a layer that draws both prints it,
    /// a chart panel's headline never does.
    /// </summary>
    public bool SentenceComparesSettings { get; init; }

    /// <summary>
    /// Where the rows were cut to a budget or a read limit: the instant from which they hold every record,
    /// so a total is 0 in an empty slot only from there. Null when the rows hold every record of the range.
    /// </summary>
    public long? CompleteFrom { get; init; }

    /// <summary>The sentence a chart layer adds when the rows it draws were cut, saying so; null when they were not.</summary>
    public string? CutNote { get; init; }

    /// <summary>The panel's range and how much it read, as one line: "2026-10-15 08:39 to 2026-10-29 08:39 UTC. 4025 readings."</summary>
    public string? Context { get; init; }

    /// <summary>Labels that replace a field's catalogue label for this run: a comparison's period names, say.</summary>
    public IReadOnlyDictionary<string, string>? FieldLabels { get; init; }

    /// <summary>
    /// Each field's <see cref="ReportField.AxisMax"/> for this run: a basal rate held for a moment
    /// (<see cref="Core.Models.V4.TempBasal.IsMomentary"/>) does not scale a chart.
    /// </summary>
    public IReadOnlyDictionary<string, double> AxisMaxima { get; init; } = new Dictionary<string, double>();

    /// <summary><see cref="AxisMaxima"/> of one basal rate field, whose rows round a rate to three decimals.</summary>
    public static IReadOnlyDictionary<string, double> BasalAxisMaxima(string field, IEnumerable<(double? Rate, bool IsMomentary)> rates) =>
        BasalAxisMaxima((field, rates));

    /// <summary><see cref="AxisMaxima"/> of several basal rate fields.</summary>
    public static IReadOnlyDictionary<string, double> BasalAxisMaxima(params (string Field, IEnumerable<(double? Rate, bool IsMomentary)> Rates)[] fields) =>
        fields
            .Select(f => (f.Field, Max: BasalAxis.CutAbove(f.Rates)))
            .Where(f => f.Max is not null)
            .ToDictionary(f => f.Field, f => ScaledRounding.Round(f.Max!.Value, 3));

    /// <summary>The hue a chart layer of these rows is drawn in, where the data names one: an event group's own hue.</summary>
    public ChartColor? Color { get; init; }

    /// <summary>
    /// The name a layer or panel of these rows gets when the spec gives none, where the rows are one group of
    /// something: one event group's label, the days a day filter kept, the weekdays read. Null for the default name.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// The words a panel of these rows is headed with where <see cref="Name"/> is a label rather than words: one event
    /// group as "Lows that start from 12:00 AM to 6:00 AM". Null to head it with <see cref="Name"/>.
    /// </summary>
    public string? Heading { get; init; }

    /// <summary>How the days fell under a day filter, where one kept only some of them.</summary>
    public ReportDayCounts? Days { get; init; }

    /// <summary>The query the panel's web report opens with, in place of the range's days; null for the range's days.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>>? LinkQuery { get; init; }
}

/// <summary>A sentence about <paramref name="About"/> (<see cref="ReportAbout"/>), the fields a chart layer must draw to print it.</summary>
internal sealed record ReportSentence(string Text, IReadOnlyList<string> About);

/// <summary>One shaded span of a band layer: its words ("Glucose P25–P75") and its low and high edge fields.</summary>
internal sealed partial record ReportBandSpan(string Label, string Low, string High)
{
    /// <summary>
    /// The spans of <paramref name="band"/> (two edges, or four: outer low, inner low, inner high, outer high), inner first.
    /// Two edges of one family share its words once, wherever the percentile sits: "Glucose P25" and "Glucose P75" are
    /// "Glucose P25–P75", and "Glucose P25, days with a low" and "Glucose P75, days with a low" are "Glucose P25–P75, days
    /// with a low". Two edges that are one range's low and high name the range: "Target low" and "Target high" are
    /// "Target range", as are "Target range low" and "Target range high". Edges of two families keep both names.
    /// </summary>
    public static IReadOnlyList<ReportBandSpan> Of(IReadOnlyList<ReportField> band)
    {
        static ReportBandSpan Span(ReportField low, ReportField high)
        {
            var a = low.Label.Split(' ');
            var b = high.Label.Split(' ');
            var differ = a.Length == b.Length ? Enumerable.Range(0, a.Length).Where(i => a[i] != b[i]).ToList() : [];
            string? label = null;
            if (a.Length > 1 && differ.Count == 1 && Percentile().Match(a[differ[0]]) is { Success: true } x
                && Percentile().Match(b[differ[0]]) is { Success: true } y && x.Groups[1].Value == y.Groups[1].Value
                && x.Groups[3].Value == y.Groups[3].Value)
            {
                var words = (string[])a.Clone();
                words[differ[0]] = $"{x.Groups[1].Value}{x.Groups[2].Value}–{y.Groups[1].Value}{y.Groups[2].Value}{x.Groups[3].Value}";
                label = string.Join(' ', words);
            }
            if (label is null && a.Length > 1 && a.Length == b.Length && differ.Count == 1 && differ[0] == a.Length - 1
                && a[^1] == "low" && b[^1] == "high")
            {
                var range = string.Join(' ', a[..^1]);
                label = range.EndsWith(" range", StringComparison.Ordinal) ? range : $"{range} range";
            }
            return new ReportBandSpan(label ?? $"{low.Label} to {high.Label}", low.Name, high.Name);
        }
        return band.Count switch
        {
            4 => [Span(band[1], band[2]), Span(band[0], band[3])],
            2 => [Span(band[0], band[1])],
            _ => [],
        };
    }

    /// <summary>One word of an edge's label that names its percentile: letters, the number, and any punctuation after it ("P25,").</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^([A-Za-z]+)(\d+)([^\w]*)$")]
    private static partial System.Text.RegularExpressions.Regex Percentile();
}

/// <summary>
/// An event cohort a panel asked for: its number (1 to 6, in the order sent), the label that names its filter, and in
/// <paramref name="Omitted"/> why the group is not shown, or null when it is.
/// </summary>
internal sealed record ReportCohort(
    int Number,
    string Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReportCohortOmission? Omitted = null);

/// <summary>
/// Why an asked event group is not shown, as data. <paramref name="Reason"/> is <c>scope</c> when the token lacks
/// <paramref name="Scope"/>, or <c>sibling</c> for an all-others group whose group <paramref name="Group"/> is not shown.
/// </summary>
internal sealed record ReportCohortOmission(
    string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Group = null)
{
    public const string ScopeReason = "scope";
    public const string SiblingReason = "sibling";
}

/// <summary>
/// How the local days of a range fell under a day filter: the days kept, every day of the range, the days that had
/// what the filter names and those that did not, and the days in neither group (only partly in the range, or
/// starting before the history the token reads).
/// </summary>
internal sealed record ReportDayCounts(int Kept, int Total, int Matching, int NotMatching, int Partial, int Undecided)
{
    public static ReportDayCounts Of(Core.Models.LoopAnalysis.DaySelection selection) => new(
        selection.Kept.Count,
        selection.Matching + selection.NotMatching + selection.Partial + selection.Undecided,
        selection.Matching, selection.NotMatching, selection.Partial, selection.Undecided);
}

internal sealed record ReportOmittedField(string Field, string Scope)
{
    /// <summary>Each of <paramref name="fields"/> whose scope <paramref name="request"/> lacks, in their order.</summary>
    public static IReadOnlyList<ReportOmittedField> Of(IEnumerable<ReportField> fields, ReportDatasetRequest request) =>
        [.. fields.Where(f => f.Scope is not null && !request.HasScope(f.Scope)).Select(f => new ReportOmittedField(f.Name, f.Scope!))];

    /// <summary>The summary's line that names the fields left out.</summary>
    public static string Line(IEnumerable<string> fields) => $"Fields omitted: {string.Join(", ", fields)} (scope not granted).";
}

/// <summary>
/// A treatment marker on a markers layer: when, which, and its amount (units of insulin, grams of carbs, glucose). An
/// <paramref name="Automatic"/> one is a bolus the algorithm gave, drawn outlined as the dashboard draws it.
/// </summary>
internal sealed record ReportMarker(long Time, ReportMarkerKind Kind, double Amount, bool Automatic = false);

/// <summary>How the rows were spaced: the interval asked for and the one the point budget allowed.</summary>
internal sealed record ReportResolution(
    int RequestedIntervalMinutes,
    int IntervalMinutes,
    int SourceRows,
    int Rows,
    bool Downsampled);

/// <summary>Glucose cut-points in the display unit, and the mg/dL in one display unit (1, or 18.0182 for mmol/L).</summary>
/// <remarks>The view needs the factor to place the continuous glucose spectrum, whose stops are in mg/dL, on a display-unit axis.</remarks>
internal sealed record ReportThresholds(double VeryLow, double Low, double High, double VeryHigh, double MgdlPerUnit)
{
    /// <summary><paramref name="thresholds"/> (mg/dL) in the display unit; the clinical consensus limits by default.</summary>
    public static ReportThresholds Of(GlycemicThresholds? thresholds, bool useMmol)
    {
        var t = thresholds ?? new GlycemicThresholds();
        return new ReportThresholds(
            ReportGlucose.Scale(t.VeryLow, useMmol),
            ReportGlucose.Scale(t.Low, useMmol),
            ReportGlucose.Scale(t.High, useMmol),
            ReportGlucose.Scale(t.VeryHigh, useMmol),
            useMmol ? GlucoseConstants.MgdlPerMmol : 1);
    }
}

/// <summary>The registered datasets, by name.</summary>
internal interface IReportDatasetRegistry
{
    IReadOnlyList<IReportDataset> All { get; }

    IReportDataset? Find(string name);
}

internal sealed class ReportDatasetRegistry(IEnumerable<IReportDataset> datasets) : IReportDatasetRegistry
{
    private readonly IReadOnlyList<IReportDataset> _all = [.. datasets.OrderBy(d => d.Name, StringComparer.Ordinal)];

    public IReadOnlyList<IReportDataset> All => _all;

    public IReportDataset? Find(string name) => _all.FirstOrDefault(d => d.Name == name);
}
