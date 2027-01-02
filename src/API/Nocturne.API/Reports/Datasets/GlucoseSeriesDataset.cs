using System.Text.Json.Serialization;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GlucoseSeriesParameters : ReportDatasetParameters
{
    public const string Name = "glucose_series";
}

/// <summary>
/// Glucose readings with the target range and the insulin, carbs and basal at each reading, read
/// through the dashboard chart's stages (<see cref="IChartDataService"/>) and redacted as its endpoint
/// redacts (<see cref="ChartDataReadScopeGuard"/>).
/// </summary>
internal sealed class GlucoseSeriesDataset : ReportDataset<GlucoseSeriesParameters>
{
    public const int Budget = 2000;

    public override string Label => "Glucose readings";

    public override string Description => "Glucose readings over time, with insulin on board, carbs on board and the basal rate.";

    public override string RequiredScope => Scope.GlucoseRead;

    /// <summary>The readings' fields, which the glucose facts and sentence are about.</summary>
    private static readonly string[] GlucoseFields = ["glucose|glucoseMgdl"];

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("time", "Time", ReportFieldKind.Time, null, "When the reading was taken, Unix milliseconds."),
        new("glucose", "Glucose", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The reading in the user's display unit (mg/dL, or mmol/L to one decimal). For a reading past the range of the sensor the row also has sensorRange, LOW or HIGH, and the number was not measured.",
            Color: ChartColor.GlucoseInRange, GlucoseScale: true, WordField: ReportField.SensorRangeWord, RunField: ReportField.StartsRunField, Aggregate: ReportAggregate.Mean),
        new("glucoseMgdl", "Glucose (mg/dL)", ReportFieldKind.Number, "mg/dL", "The reading in mg/dL. For a reading past the range of the sensor the row also has sensorRange, LOW or HIGH, and the number was not measured.",
            Color: ChartColor.GlucoseInRange, WordField: ReportField.SensorRangeWord, RunField: ReportField.StartsRunField, Aggregate: ReportAggregate.Mean),
        new("direction", "Trend", ReportFieldKind.Category, null,
            "The trend arrow: TripleUp, DoubleUp, SingleUp, FortyFiveUp, Flat, FortyFiveDown, SingleDown, DoubleDown, TripleDown, or empty. Empty in place of Flat for a reading past the range of the sensor."),
        new("targetLow", "Target range low", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The lower limit of the in-range band, 70 mg/dL (3.9 mmol/L), the clinical consensus limit the reports use. Not the user's profile target.",
            Color: ChartColor.GlucoseInRange, Step: true, Aggregate: ReportAggregate.Last, Setting: ReportSetting.FixedLimit),
        new("targetHigh", "Target range high", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The upper limit of the in-range band, 180 mg/dL (10.0 mmol/L), the clinical consensus limit the reports use. Not the user's profile target.",
            Color: ChartColor.GlucoseInRange, Step: true, Aggregate: ReportAggregate.Last, Setting: ReportSetting.FixedLimit),
        new("iob", "IOB", ReportFieldKind.Number, "U", "Insulin on board at the reading.",
            Scope.TreatmentsRead, ChartColor.InsulinBolus, Aggregate: ReportAggregate.Mean),
        new("cob", "COB", ReportFieldKind.Number, "g", "Carbs on board at the reading.",
            Scope.TreatmentsRead, ChartColor.Carbs, Aggregate: ReportAggregate.Mean),
        new("basalRate", "Basal rate", ReportFieldKind.Number, "U/h", "The basal rate running at the reading.",
            Scope.TreatmentsRead, ChartColor.InsulinBasal, Step: true, Aggregate: ReportAggregate.Last) { NullEnds = true },
        new(ReportField.StartsRunField, "Starts a run", ReportFieldKind.Category, null, "'yes' for a reading that readings are missing before.", Companion: true),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Points, ReportMark.Area, ReportMark.Band];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Band => new ReportLayerBindings { X = "time", Edges = ["targetLow", "targetHigh"] },
        ReportMark.Line or ReportMark.Points or ReportMark.Area => new ReportLayerBindings { X = "time", Y = ["glucose"] },
        _ => null,
    };

    public override TimeSpan DefaultRange => TimeSpan.FromHours(6);

    public override int PointBudget => Budget;

    /// <summary>
    /// A whole read keeps every reading (a source or a layer folded onto a grid), so it is cached apart from a sampled
    /// one; both are rows of one chart read (<see cref="ReportRunCache.ChartAsync"/>), so the read cap counts them once.
    /// </summary>
    public override string? ReadVariant(ReportReadShape shape) => shape.Whole ? "whole" : null;

    public override string? SharedRead(GlucoseSeriesParameters parameters) => Name;

    public override bool FoldsWhole => true;

    public override async Task<ReportDatasetOutput> RunAsync(GlucoseSeriesParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var data = await request.Cache.ChartAsync(request, cancellationToken);
        RecordReads(data, request.ReadLog);
        var interval = request.Whole ? 1 : IntervalFor(request.From, request.To, 1, Budget);
        var sampled = Downsample(data.GlucoseData, request.From.ToUnixTimeMilliseconds(), interval);
        var omitted = ReportOmittedField.Of(Fields, request);

        var statistics = request.Services.GetRequiredService<IStatisticsService>();
        var counted = await request.Cache.GlucoseAsync(request, cancellationToken);
        var thresholds = GlucoseSummary.Thresholds(data.Thresholds);
        var (facts, sentence, context) = GlucoseSummary.Facts(data.Thresholds, counted, statistics, request.UseMmol, request.From, request.To, request.Clock);
        return new ReportDatasetOutput
        {
            Rows = Rows(sampled, data, thresholds, request.UseMmol),
            Summary = GlucoseSummary.Build(data.Thresholds, counted, statistics, request.UseMmol, request.From, request.To, [.. omitted.Select(o => o.Field)], request.Clock),
            Facts = [.. facts.Select(f => f.Of(GlucoseFields))],
            Sentence = sentence,
            SentenceAbout = GlucoseFields,
            Context = context,
            Omitted = omitted,
            AxisMaxima = ReportDatasetOutput.BasalAxisMaxima("basalRate", data.BasalSeries.Select(p => (p.BasalRate, p.IsMomentary))),
            Thresholds = ReportThresholds.Of(thresholds, request.UseMmol),
            Resolution = new ReportResolution(1, interval, data.GlucoseData.Count, sampled.Count, sampled.Count < data.GlucoseData.Count),
        };
    }

    /// <summary>
    /// The row spacing: the interval asked for, or the coarser one that keeps a series of
    /// <paramref name="from"/> to <paramref name="to"/> within <paramref name="budget"/> rows.
    /// </summary>
    internal static int IntervalFor(DateTimeOffset from, DateTimeOffset to, int requested, int budget) =>
        Math.Max(requested, (int)Math.Ceiling((to - from).TotalMinutes / budget));

    /// <summary>
    /// The first reading in each <paramref name="intervalMinutes"/> slot counted from
    /// <paramref name="fromMills"/>: real readings, none averaged, so a low stays as low as it was read.
    /// A reading keeps its mark only after a gap of a slot or more (<see cref="GlucoseGaps.StartsAcrossBuckets"/>).
    /// </summary>
    internal static List<GlucosePointDto> Downsample(IEnumerable<GlucosePointDto> readings, long fromMills, int intervalMinutes)
    {
        var slot = intervalMinutes * 60_000L;
        var kept = new List<GlucosePointDto>();
        long? last = null;
        long? before = null;
        foreach (var reading in readings.OrderBy(r => r.Time))
        {
            var shortGap = reading.StartsRun && reading.Time - before < slot;
            before = reading.Time;
            var index = Math.Max(0, reading.Time - fromMills) / slot;
            if (index == last)
                continue;
            kept.Add(!shortGap ? reading : new GlucosePointDto
            {
                Time = reading.Time,
                Sgv = reading.Sgv,
                Direction = reading.Direction,
                DataSource = reading.DataSource,
                OutsideSensorRange = reading.OutsideSensorRange,
                UnsmoothedBehindMgdl = reading.UnsmoothedBehindMgdl,
            });
            last = index;
        }
        return kept;
    }

    private static List<IReadOnlyDictionary<string, object?>> Rows(
        List<GlucosePointDto> readings,
        DashboardChartData data,
        GlycemicThresholds thresholds,
        bool useMmol)
    {
        var low = ReportGlucose.Scale(thresholds.TargetBottom, useMmol);
        var high = ReportGlucose.Scale(thresholds.TargetTop, useMmol);
        var iob = data.IobSeries.OrderBy(p => p.Timestamp).ToList();
        var cob = data.CobSeries.OrderBy(p => p.Timestamp).ToList();
        var basal = data.BasalSeries.OrderBy(p => p.Timestamp).ToList();

        return [.. readings.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["time"] = r.Time,
            ["glucose"] = ReportGlucose.Scale(r.Sgv, useMmol),
            ["glucoseMgdl"] = Math.Round(r.Sgv),
            [ReportField.StartsRunField] = r.StartsRun ? "yes" : null,
            ["direction"] = r.OutsideSensorRange is not null && DirectionExtensions.Parse(r.Direction) == Direction.Flat ? null : r.Direction,
            [ReportField.SensorRangeWord] = r.OutsideSensorRange?.ToShownText(),
            ["targetLow"] = low,
            ["targetHigh"] = high,
            ["iob"] = AtOrBefore(iob, r.Time, p => p.Timestamp, p => p.Value is { } v ? ScaledRounding.Round(v, 2) : null),
            ["cob"] = AtOrBefore(cob, r.Time, p => p.Timestamp, p => p.Value is { } v ? ScaledRounding.Round(v, 1) : null),
            ["basalRate"] = AtOrBefore(basal, r.Time, p => p.Timestamp, p => p.BasalRate),
        })];
    }

    /// <summary>The value of the last point of <paramref name="series"/> at or before <paramref name="time"/>.</summary>
    internal static double? AtOrBefore<T>(List<T> series, long time, Func<T, long> timestamp, Func<T, double?> value)
    {
        int lo = 0, hi = series.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (timestamp(series[mid]) <= time)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return found < 0 ? null : value(series[found]);
    }

    /// <summary>
    /// What a run serves of the redacted payload: the readings, and the IOB, COB and basal series
    /// its rows carry. Redaction has already emptied what the token's scopes do not cover.
    /// </summary>
    internal static void RecordReads(DashboardChartData data, ReportReadLog readLog)
    {
        if (data.GlucoseData.Count > 0)
            readLog.Record(ReportReadCategory.Glucose, data.GlucoseData.Count);
        var treatments = data.IobSeries.Count + data.CobSeries.Count + data.BasalSeries.Count(p => p.Rate is not null);
        if (treatments > 0)
            readLog.Record(ReportReadCategory.Treatments, treatments);
    }
}
