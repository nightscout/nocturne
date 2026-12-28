using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Extensions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GlucoseDistributionParameters : GlucoseAnalysisParameters
{
    public const string Name = "glucose_distribution";
}

/// <summary>
/// The range's time in each clinical glucose band, from the analysis <c>glucose_statistics</c> reads
/// (<see cref="GlucoseStatisticsDataset.AnalyseAsync"/>): the split the AGP report's time in range
/// bar draws. Drawn as a bar, one row per band, each row carrying its band's theme colour; as stat
/// tiles, one row with a field per band.
/// </summary>
internal sealed class GlucoseDistributionDataset : ReportDataset<GlucoseDistributionParameters>
{
    public override string Label => "Time in each glucose range";

    public override string Description => "The percent of the time in each glucose range.";

    public override string RequiredScope => Scope.GlucoseRead;

    private static readonly IReadOnlyList<ReportField> BarFields =
    [
        new("band", "Band", ReportFieldKind.Category, null, "The glucose band.", ColorField: "color"),
        new("range", "Range", ReportFieldKind.Category, null, "The band's limits, in the display unit."),
        new("percent", "Time", ReportFieldKind.Percent, "%", "Percent of the covered time in the band.", Aggregate: ReportAggregate.Mean),
        new("minutes", "Minutes", ReportFieldKind.Number, "min", "Minutes in the band over the range.", Aggregate: ReportAggregate.Sum),
        new("color", "Color", ReportFieldKind.Category, null, "The band's theme color. Its bar is drawn in this color."),
    ];

    private static readonly IReadOnlyList<ReportField> TileFields =
    [
        new("veryLow", "Very low", ReportFieldKind.Percent, "%", "Percent of the covered time very low.", Color: ChartColor.GlucoseVeryLow, Aggregate: ReportAggregate.Mean),
        new("low", "Low", ReportFieldKind.Percent, "%", "Percent of the covered time low.", Color: ChartColor.GlucoseLow, Aggregate: ReportAggregate.Mean),
        new("inRange", "In range", ReportFieldKind.Percent, "%", "Percent of the covered time in range.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("high", "High", ReportFieldKind.Percent, "%", "Percent of the covered time high.", Color: ChartColor.GlucoseHigh, Aggregate: ReportAggregate.Mean),
        new("veryHigh", "Very high", ReportFieldKind.Percent, "%", "Percent of the covered time very high.", Color: ChartColor.GlucoseVeryHigh, Aggregate: ReportAggregate.Mean),
    ];

    public override IReadOnlyList<ReportField> Fields { get; } = [.. BarFields, PeriodField, .. TileFields];

    private static readonly ReportField PeriodField =
        new("period", "Period", ReportFieldKind.Category, null, "The range, as one category: bind it as x with the band fields as y for one stacked bar.");

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.Chart ? [.. BarFields, PeriodField, .. TileFields] : TileFields;

    /// <summary>Tiles, or bars along <c>period</c>: one row for the whole range, the bands as its columns.</summary>
    internal static bool OneRow(ReportDatasetRequest request) =>
        request.Kind != ReportPanelKind.Chart || request.X == PeriodField.Name;

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark == ReportMark.Bars
        ? new ReportLayerBindings { X = "band", Y = ["percent"], Stacked = false }
        : null;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Bars];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override int PointBudget => 5;

    /// <summary>One clinical band: its key, its words, its limits in mg/dL (null for open) and its colour.</summary>
    internal sealed record Band(string Key, string Label, double? Low, double? High, ChartColor Color, double Percent, double Minutes);

    public override async Task<ReportDatasetOutput> RunAsync(GlucoseDistributionParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var (_, analysis) = await GlucoseStatisticsDataset.AnalyseAsync(request, cancellationToken);
        var count = analysis.BasicStats.Count;
        var bands = Bands(analysis.TimeInRange);
        var useMmol = request.UseMmol;

        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows = count == 0 ? []
            : !OneRow(request)
                ? [.. bands.Select(b => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["band"] = b.Label,
                    ["range"] = Limits(b, useMmol),
                    ["percent"] = ScaledRounding.Round(b.Percent, 1),
                    ["minutes"] = Math.Round(b.Minutes),
                    ["color"] = b.Color,
                })]
                : [new Dictionary<string, object?>(bands.Select(b => KeyValuePair.Create(b.Key, (object?)ScaledRounding.Round(b.Percent, 1))))
                {
                    [PeriodField.Name] = $"{request.Clock.Date(request.From)} to {request.Clock.Date(request.To.AddTicks(-1))}",
                }];

        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = Summarise(bands, count, request.From, request.To, useMmol, request.Clock),
            Facts = count == 0 ? [] : [.. bands.Select(b => ReportFacts.Percent(b.Label, ScaledRounding.Round(b.Percent, 1), LimitsNote(b, useMmol)).Of("percent|minutes"))],
            Sentence = count == 0
                ? "No glucose readings in this period."
                : $"Below range, total: {ReportFacts.Number(bands[0].Percent + bands[1].Percent)}%. "
                    + $"Above range, total: {ReportFacts.Number(bands[3].Percent + bands[4].Percent)}%.",
            Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(count, "reading")}.",
        };
    }

    /// <summary>The five bands, lowest first, with the analysis's limits and time.</summary>
    internal static IReadOnlyList<Band> Bands(TimeInRangeMetrics tir)
    {
        var t = tir.Thresholds ?? new GlycemicThresholds();
        var p = tir.Percentages;
        var d = tir.Durations;
        return
        [
            new("veryLow", "Very low", null, t.VeryLow, ChartColor.GlucoseVeryLow, p.VeryLow, d.VeryLow),
            new("low", "Low", t.VeryLow, t.Low, ChartColor.GlucoseLow, p.Low, d.Low),
            new("inRange", "In range", t.TargetBottom, t.TargetTop, ChartColor.GlucoseInRange, p.Target, d.Target),
            new("high", "High", t.High, t.VeryHigh, ChartColor.GlucoseHigh, p.High, d.High),
            new("veryHigh", "Very high", t.VeryHigh, null, ChartColor.GlucoseVeryHigh, p.VeryHigh, d.VeryHigh),
        ];
    }

    private static string Limits(Band band, bool useMmol) => LimitsNote(band, useMmol).Text;

    private static ReportText LimitsNote(Band band, bool useMmol)
    {
        var unit = ReportFacts.GlucoseUnit(useMmol);
        ReportNumber G(double mgdl) => ReportFacts.GlucoseNumber(mgdl, useMmol);
        return (band.Low, band.High) switch
        {
            (null, { } high) => $"below {G(high)} {unit}",
            ({ } low, null) => $"above {G(low)} {unit}",
            ({ } low, { } high) => $"{G(low)}-{G(high)} {unit}",
            _ => ReportText.Words(""),
        };
    }

    internal static string Summarise(IReadOnlyList<Band> bands, int readings, DateTimeOffset from, DateTimeOffset to, bool useMmol, ReportClock? clock = null)
    {
        var head = string.Create(CultureInfo.InvariantCulture,
            $"Glucose distribution from {ReportFacts.Window(from, to, clock)}.");
        if (readings == 0)
            return head + "\nNo glucose readings in this period.";

        var parts = bands.Select(b =>
            $"{b.Label.ToLowerInvariant()} ({Limits(b, useMmol)}) {b.Percent.ToString("0.#", CultureInfo.InvariantCulture)}%");
        return string.Join('\n',
            head,
            string.Create(CultureInfo.InvariantCulture, $"Readings: {readings}."),
            $"Time in each band: {string.Join(", ", parts)}.");
    }
}
