using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports.Datasets;

/// <summary>
/// The parameters of a dataset read from the run's glucose analysis (<see cref="ReportRunCache.AnalysisAsync"/>).
/// </summary>
internal abstract record GlucoseAnalysisParameters : ReportDatasetParameters
{
    /// <summary>
    /// Whether the analysis measures against the standard's fixed consensus ranges, as an AGP does
    /// (<see cref="TargetGroups.Default"/>), in place of the person's target group.
    /// </summary>
    [Description("Measure against the standard's fixed consensus ranges (70-180 mg/dL), as an AGP does, not the person's target group.")]
    [DisplayName("Standard ranges")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StandardRanges { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GlucoseStatisticsParameters : GlucoseAnalysisParameters
{
    public const string Name = "glucose_statistics";
}

/// <summary>
/// One row of glucose statistics over the range, computed as <c>GET /api/v4/statistics/range-analytics</c>
/// computes them: the canonical stream, <see cref="IStatisticsService.AnalyzeGlucoseDataExtended"/>,
/// the population's target range. With treatments.read, the insulin and carbs per day as
/// <c>GET /api/v4/statistics/insulin-delivery-stats</c> computes them, where the token also reads therapy settings
/// (<see cref="ReportRunCache.InsulinFiguresAsync"/>). From the same analysis and insulin figures,
/// the other figures of the comparison report, each as <see cref="PeriodComparisonCalculator"/> gives one period's
/// (<see cref="ComparisonFigures"/>).
/// </summary>
internal sealed class GlucoseStatisticsDataset : ReportDataset<GlucoseStatisticsParameters>
{
    public override string Label => "Glucose statistics";

    public override string Description => "Time in range, mean, GMI, CV and the other glucose figures of the range.";

    public override string RequiredScope => Scope.GlucoseRead;

    /// <summary>The field that says how much of the range the sensor covered, which a glucose figure's judgement states.</summary>
    internal const string CoverageField = "sensorWornPercent";

    private static readonly ReportFlagFact GlucoseFact = new(ReportFlagFactKind.Period, ReportRangeFamily.None, CoverageField);

    /// <summary>
    /// The very low and very high limits of the consensus bands, which no population changes. The edges of the target
    /// range follow the person's target group (<see cref="ReportRunCache.PopulationAsync"/>), so a fact names none:
    /// its judgement states them (<see cref="ReportFlagFact.RangeFields"/>).
    /// </summary>
    private static readonly GlycemicThresholds Limits = new();

    private static readonly ReportFlagFact ConsensusRangeFact = new(ReportFlagFactKind.Period, ReportRangeFamily.Consensus, CoverageField)
    {
        RangeFields = new("targetLow", "targetHigh"),
    };

    private static readonly ReportFlagFact OwnRangeFact = new(ReportFlagFactKind.Period, ReportRangeFamily.Own, CoverageField)
    {
        BoundFields = new(OwnRange.LowField, OwnRange.HighField, OwnRange.VariesField),
    };

    private static ReportFlagFact Consensus(FlagFactBandKind kind, double? from, double? to) =>
        ConsensusRangeFact with { Band = new CustomReportFlagFactBand(kind, from, to) };

    private static ReportFlagFact Own(FlagFactBandKind kind) =>
        OwnRangeFact with { Band = new CustomReportFlagFactBand(kind, null, null) };

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("timeInRangePercent", "Time in consensus range", ReportFieldKind.Percent, "%",
            "Percent of the covered time with glucose in the consensus target range.", Color: ChartColor.GlucoseInRange)
            { FlagFact = Consensus(FlagFactBandKind.InRange, null, null) },
        new("timeBelow", "Time below consensus range", ReportFieldKind.Percent, "%",
            "Percent of the covered time with glucose below the consensus target range (low and very low).", Color: ChartColor.GlucoseLow)
            { FlagFact = Consensus(FlagFactBandKind.Below, null, null) },
        new("timeVeryLow", "Time very low", ReportFieldKind.Percent, "%",
            "Percent of the covered time with glucose below the consensus very low limit.",
            Color: ChartColor.GlucoseVeryLow)
            { FlagFact = Consensus(FlagFactBandKind.VeryLow, null, Limits.VeryLow) },
        new("timeAbove", "Time above consensus range", ReportFieldKind.Percent, "%",
            "Percent of the covered time with glucose above the consensus target range (high and very high).", Color: ChartColor.GlucoseHigh)
            { FlagFact = Consensus(FlagFactBandKind.Above, null, null) },
        new("timeVeryHigh", "Time very high", ReportFieldKind.Percent, "%",
            "Percent of the covered time with glucose above the consensus very high limit.",
            Color: ChartColor.GlucoseVeryHigh)
            { FlagFact = Consensus(FlagFactBandKind.VeryHigh, Limits.VeryHigh, null) },
        new("mean", "Mean glucose", ReportFieldKind.Number, ReportField.GlucoseUnit, "The mean glucose, in the display unit.")
            { FlagFact = GlucoseFact },
        new("gmi", "GMI", ReportFieldKind.Number, "%", "Glucose management indicator: the A1c the mean glucose predicts.")
            { FlagFact = GlucoseFact },
        new("cv", "CV", ReportFieldKind.Percent, "%", "Coefficient of variation: SD as a percent of the mean. 36% or less is the consensus target.")
            { FlagFact = GlucoseFact },
        new("sd", "SD", ReportFieldKind.Number, ReportField.GlucoseUnit, "Standard deviation of glucose, in the display unit.")
            { FlagFact = GlucoseFact },
        new("readings", "Readings", ReportFieldKind.Number, null, "The number of glucose readings in the range."),
        new("targetLow", "Range low", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The lower limit of the target range the time in range was measured against.", Setting: ReportSetting.FixedLimit),
        new("targetHigh", "Range high", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The upper limit of the target range the time in range was measured against.", Setting: ReportSetting.FixedLimit),
        new(CoverageField, "Sensor worn", ReportFieldKind.Percent, "%", "Percent of the range the sensor sent readings.")
            { FlagFact = ReportFlagFact.Period },
        new("timeInOwnRange", "Time in own range", ReportFieldKind.Percent, "%",
            "Percent of the covered time with glucose in the person's own target range schedule.", Scope.TherapyRead, ChartColor.GlucoseInRange)
            { FlagFact = Own(FlagFactBandKind.InRange) },
        new("timeBelowOwnRange", "Time below own range", ReportFieldKind.Percent, "%",
            "Percent of the covered time with glucose below the person's own target range schedule.", Scope.TherapyRead, ChartColor.GlucoseLow)
            { FlagFact = Own(FlagFactBandKind.Below) },
        new("timeAboveOwnRange", "Time above own range", ReportFieldKind.Percent, "%",
            "Percent of the covered time with glucose above the person's own target range schedule.", Scope.TherapyRead, ChartColor.GlucoseHigh)
            { FlagFact = Own(FlagFactBandKind.Above) },
        new(OwnRange.LowField, "Own range low", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The lowest low of the person's own target range schedule.", Scope.TherapyRead, Setting: ReportSetting.Profile),
        new(OwnRange.HighField, "Own range high", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The highest high of the person's own target range schedule.", Scope.TherapyRead, Setting: ReportSetting.Profile),
        new(OwnRange.VariesField, "Own range varies", ReportFieldKind.Category, null,
            "yes when the person's own target range changes over the day, so its low and high are its widest edges.", Scope.TherapyRead),
        new("tdd", "Insulin per day", ReportFieldKind.Number, "U",
            "Total daily dose: bolus and basal insulin over the range, per day, as the Nocturne insulin delivery report computes it.",
            Scope.TreatmentsRead, ChartColor.InsulinBolus) { FlagFact = ReportFlagFact.Period },
        new("basalPercent", "Basal share", ReportFieldKind.Percent, "%", "Basal insulin as a percent of all insulin delivered.",
            Scope.TreatmentsRead, ChartColor.InsulinBasal) { FlagFact = ReportFlagFact.Period },
        new("carbsPerDay", "Carbs per day", ReportFieldKind.Number, "g", "Carbs entered over the range, per day.",
            Scope.TreatmentsRead, ChartColor.Carbs) { FlagFact = ReportFlagFact.Period },
        .. ComparisonFigures.Select(ComparisonField),
        BasalEstimatedField,
        BasalScheduleMissingField,
        .. SensorRangeShareFields.Of("covered time"),
    ];

    /// <summary>
    /// Says the basal behind the insulin figures of a row is not exact (<see cref="DeliveredBasal.IsEstimated"/>).
    /// A row has it with each of them; a panel shows it only by name.
    /// </summary>
    internal static readonly ReportField BasalEstimatedField = new(
        "basalEstimated", "Basal not exact", ReportFieldKind.Category, null,
        "true when the basal insulin is not exact: some time has no known basal, basal injections and a pump are both "
        + "in the period, or basal injections cover it and none was given in it. A token that does not read therapy "
        + "settings has no known basal where the pump reported nothing.",
        Scope.TreatmentsRead)
    {
        OnRequest = true,
    };

    /// <summary>
    /// How long the insulin figures of a row leave out (<see cref="DeliveredBasal.ScheduleMissingHours"/>), beside
    /// <see cref="BasalEstimatedField"/>.
    /// </summary>
    internal static readonly ReportField BasalScheduleMissingField = new(
        "basalScheduleMissingHours", "Time with no basal schedule available", ReportFieldKind.Number, "h",
        "Hours whose basal could only come from the basal schedule, where no schedule is set or a shared link does not "
        + "show it. The insulin figures leave them out. 0 for a token that does not read therapy settings.",
        Scope.TreatmentsRead,
        Setting: ReportSetting.Profile)
    {
        OnRequest = true,
    };

    /// <summary>
    /// The value of <see cref="BasalScheduleMissingField"/>. A reader the schedule is withheld from is never told that
    /// one is missing, so at most one of the two is above 0.
    /// </summary>
    internal static double ScheduleMissingHours(double missing, double withheld) => missing + withheld;

    /// <summary>What a text that gives an insulin figure adds when the figure leaves time out; empty when it leaves none.</summary>
    internal static string ScheduleMissingNote(object? hours, string? of = null) =>
        hours is double missing and > 0 ? $" Basal schedule not available for {ReportFacts.Number(missing)} h{of}." : "";

    /// <summary>
    /// The figures of the comparison report served as fields here, each under its row key there, with that report's
    /// words and <see cref="PeriodComparisonCalculator"/>'s value and precision. Each is a period flag fact, and a
    /// panel shows it only by name (<see cref="ReportField.OnRequest"/>).
    /// </summary>
    internal static readonly IReadOnlyList<PeriodComparisonDataset.Figure> ComparisonFigures =
        [.. PeriodComparisonDataset.Figures.Where(f => f.Description is not null)];

    /// <summary>The word a median that is a stand-in shows in place of its number.</summary>
    private const string MedianWord = "medianSensorRange";

    /// <summary>
    /// A figure of how much data there is, like <see cref="CoverageField"/>, and an insulin figure, like <c>tdd</c>,
    /// are judged without a coverage.
    /// </summary>
    private static ReportField ComparisonField(PeriodComparisonDataset.Figure figure) => new(
        figure.Key,
        figure.Label,
        figure.Unit == "%" ? ReportFieldKind.Percent : ReportFieldKind.Number,
        figure.Unit switch
        {
            "" => null,
            PeriodComparisonDataset.GlucoseUnitToken => ReportField.GlucoseUnit,
            var unit => unit,
        },
        figure.Description!,
        figure.Insulin ? Scope.TreatmentsRead : null,
        figure.Color,
        WordField: figure.Metric == PeriodComparisonMetric.Median ? MedianWord : null)
    {
        OnRequest = true,
        FlagFact = figure.Insulin || figure.Group == PeriodComparisonDataset.DataQualityGroup ? ReportFlagFact.Period : GlucoseFact,
    };

    /// <summary>The fields of the person's own target range: the widest edges of its schedule, and whether it changes over the day.</summary>
    internal static class OwnRange
    {
        public const string LowField = "ownRangeLow";
        public const string HighField = "ownRangeHigh";
        public const string VariesField = "ownRangeVaries";
    }

    /// <summary>
    /// The fields read from insulin and carb records, left out without <see cref="Scope.TreatmentsRead"/>. The records are
    /// read only for a read that names one of them, or names no fields (<see cref="WantsInsulin"/>).
    /// </summary>
    internal static readonly IReadOnlyList<string> InsulinFields = ["tdd", "basalPercent", "carbsPerDay"];

    /// <summary>
    /// The <see cref="ComparisonFigures"/> read from insulin and carb records. Without <see cref="Scope.TreatmentsRead"/>,
    /// a read names as omitted those it was asked for (<see cref="ReportDatasetRequest.Fields"/>), so a panel that
    /// shows none of them says nothing of them.
    /// </summary>
    internal static readonly IReadOnlyList<string> ComparisonInsulinFields =
        [.. ComparisonFigures.Where(f => f.Insulin).Select(f => f.Key)];

    /// <summary>
    /// The insulin fields a panel shows only by name: <see cref="ComparisonInsulinFields"/>, <see cref="BasalEstimatedField"/>
    /// and <see cref="BasalScheduleMissingField"/>.
    /// Without <see cref="Scope.TreatmentsRead"/>, a read names as omitted only those it was asked for.
    /// </summary>
    private static readonly IReadOnlyList<string> OnRequestInsulinFields = [.. ComparisonInsulinFields, BasalEstimatedField.Name, BasalScheduleMissingField.Name];

    /// <summary>
    /// The fields measured against the person's target range schedule, read only for a read that names one of them
    /// (<see cref="ReportDatasetRequest.Fields"/>; a panel names these and <see cref="ComparisonInsulinFields"/> among
    /// its columns through <see cref="PanelShape"/>). Without
    /// <see cref="Scope.TherapyRead"/>, which <c>daily_profile</c> also takes for the target range, such a read leaves
    /// them out.
    /// </summary>
    internal static readonly IReadOnlyList<string> OwnRangeFields =
        ["timeInOwnRange", "timeBelowOwnRange", "timeAboveOwnRange", OwnRange.LowField, OwnRange.HighField, OwnRange.VariesField];

    /// <summary>A panel that names its columns reads the own-range and insulin fields among them; one that names none reads the default.</summary>
    public override ReportReadShape PanelShape(IReadOnlyList<string> columns) =>
        columns.Count == 0
            ? ReportReadShape.Panel
            : new ReportReadShape([.. columns.Where(c => OwnRangeFields.Contains(c) || IsInsulinField(c))]);

    /// <remarks>
    /// A read of insulin names the <see cref="OnRequestInsulinFields"/> it asks for, which a caller without
    /// <see cref="Scope.TreatmentsRead"/> is told were left out.
    /// </remarks>
    public override string? ReadVariant(ReportReadShape shape)
    {
        List<string> parts = WantsInsulin(shape.Fields) ? [.. AskedInsulin(shape.Fields)] : ["no-insulin"];
        if (WantsOwnRange(shape.Fields))
            parts.Insert(0, "own-range");
        return parts.Count == 0 ? null : string.Join(',', parts);
    }

    private static bool WantsOwnRange(IReadOnlyList<string>? fields) => fields?.Any(OwnRangeFields.Contains) == true;

    /// <summary>
    /// Whether a read of <paramref name="fields"/> reads the insulin and carb records: it names one of
    /// <see cref="InsulinFields"/> or <see cref="OnRequestInsulinFields"/>, or no fields.
    /// </summary>
    internal static bool WantsInsulin(IReadOnlyList<string>? fields) => fields is null || fields.Any(IsInsulinField);

    private static bool IsInsulinField(string field) => InsulinFields.Contains(field) || OnRequestInsulinFields.Contains(field);

    /// <summary>The <see cref="OnRequestInsulinFields"/> among <paramref name="fields"/>, in the catalogue's order.</summary>
    private static IEnumerable<string> AskedInsulin(IReadOnlyList<string>? fields) =>
        fields is null ? [] : OnRequestInsulinFields.Where(fields.Contains);

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override int PointBudget => 1;

    public override async Task<ReportDatasetOutput> RunAsync(GlucoseStatisticsParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var therapy = request.HasScope(Scope.TherapyRead);
        var ownRange = WantsOwnRange(request.Fields);
        var (entries, analysis) = await AnalyseAsync(request, cancellationToken);

        var useMmol = request.UseMmol;
        var count = analysis.BasicStats.Count;
        var percentages = analysis.TimeInRange.Percentages;
        var thresholds = analysis.TimeInRange.Thresholds ?? new GlycemicThresholds();
        double? IfAny(double value) => count == 0 ? null : value;

        var row = new Dictionary<string, object?>
        {
            ["timeInRangePercent"] = IfAny(ScaledRounding.Round(percentages.Target, 1)),
            ["timeBelow"] = IfAny(ScaledRounding.Round(percentages.VeryLow + percentages.Low, 1)),
            ["timeVeryLow"] = IfAny(ScaledRounding.Round(percentages.VeryLow, 1)),
            ["timeAbove"] = IfAny(ScaledRounding.Round(percentages.High + percentages.VeryHigh, 1)),
            ["timeVeryHigh"] = IfAny(ScaledRounding.Round(percentages.VeryHigh, 1)),
            ["mean"] = IfAny(ReportGlucose.Scale(analysis.BasicStats.Mean, useMmol)),
            ["gmi"] = IfAny(ScaledRounding.Round(analysis.GMI.Value, 1)),
            ["cv"] = analysis.GlycemicVariability is { } variability && count > 0
                ? ScaledRounding.Round(variability.CoefficientOfVariation, 1)
                : null,
            ["sd"] = IfAny(ReportGlucose.Scale(analysis.BasicStats.StandardDeviation, useMmol)),
            ["readings"] = count,
            ["targetLow"] = ReportGlucose.Scale(thresholds.TargetBottom, useMmol),
            ["targetHigh"] = ReportGlucose.Scale(thresholds.TargetTop, useMmol),
        };

        SensorRangeShareFields.Put(row, analysis.TimeInRange.OutsideSensorRange, count > 0);
        var estimate = SensorRangeShareFields.Note(analysis.TimeInRange.OutsideSensorRange);
        row[CoverageField] = IfAny(ScaledRounding.Round(analysis.DataQuality.CgmActivePercent, 1));

        if (therapy && ownRange)
        {
            var own = count == 0 ? null : await OwnRangeAsync(request, entries, cancellationToken);
            var ranges = own?.Schedule.Entries;
            row["timeInOwnRange"] = own?.Time is { } inOwn ? ScaledRounding.Round(inOwn.InRangePercent, 1) : null;
            row["timeBelowOwnRange"] = own?.Time is { } belowOwn ? ScaledRounding.Round(belowOwn.BelowRangePercent, 1) : null;
            row["timeAboveOwnRange"] = own?.Time is { } aboveOwn ? ScaledRounding.Round(aboveOwn.AboveRangePercent, 1) : null;
            row[OwnRange.LowField] = ranges is null ? null : ReportGlucose.Scale(ranges.Min(e => e.Low), useMmol);
            row[OwnRange.HighField] = ranges is null ? null : ReportGlucose.Scale(ranges.Max(e => e.High), useMmol);
            row[OwnRange.VariesField] = ranges is null ? null : ranges.Select(e => (e.Low, e.High)).Distinct().Count() > 1 ? "yes" : "no";
        }

        var treatments = request.HasScope(Scope.TreatmentsRead);
        var insulinRead = treatments && WantsInsulin(request.Fields);
        var insulin = insulinRead ? await InsulinAsync(request, cancellationToken) : null;
        if (insulinRead)
        {
            row["tdd"] = insulin is null ? null : ScaledRounding.Round(insulin.Tdd, 1);
            row["basalPercent"] = insulin is { TotalInsulin: > 0, BasalPercent: { } share } ? ScaledRounding.Round(share, 1) : null;
            row[BasalEstimatedField.Name] = insulin?.IsBasalEstimated;
            row[BasalScheduleMissingField.Name] = insulin is null ? null : ScheduleMissingHours(insulin.BasalScheduleMissingHours, insulin.BasalScheduleWithheldHours);
            row["carbsPerDay"] = insulin is null ? null : ScaledRounding.Round(insulin.CarbsPerDay, 0);
        }

        var period = new PeriodComparisonCalculator.PeriodFigures(
            new ReportAnalysisResult { Analysis = analysis }, insulin ?? new InsulinDeliveryStatistics());
        var units = useMmol ? GlucoseUnit.Mmol : GlucoseUnit.MgDl;
        foreach (var figure in ComparisonFigures.Where(f => insulinRead || !f.Insulin))
            row[figure.Key] = PeriodComparisonDataset.Finite(PeriodComparisonCalculator.Value(period, figure.Metric, units));

        row[MedianWord] = analysis.BasicStats.Percentiles.OutsideSensorRange?.P50?.ToShownText();

        IReadOnlyList<ReportOmittedField> omitted =
        [
            .. treatments ? [] : InsulinFields.Concat(AskedInsulin(request.Fields)).Select(f => new ReportOmittedField(f, Scope.TreatmentsRead)),
            .. therapy || !ownRange ? [] : OwnRangeFields.Select(f => new ReportOmittedField(f, Scope.TherapyRead)),
        ];

        return new ReportDatasetOutput
        {
            Rows = [row],
            Summary = Summarise(row, request.From, request.To, useMmol, [.. omitted.Select(o => o.Field)], request.Clock)
                + (estimate is null ? "" : "\n" + estimate),
            Facts = FactsOf(row, useMmol),
            Sentence = SentenceOf(row, useMmol, insulinRead) + (estimate is null ? "" : " " + estimate),
            Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(count, "reading")}.",
            Omitted = omitted,
        };
    }

    /// <summary>
    /// The canonical readings over the request's range and their analysis, as
    /// <c>GET /api/v4/statistics/range-analytics</c> computes it, shared by the run's panels over the
    /// same range (<see cref="ReportRunCache"/>), which records the readings for the audit once.
    /// </summary>
    internal static async Task<(IReadOnlyList<SensorGlucose> Entries, ExtendedGlucoseAnalytics Analysis)> AnalyseAsync(
        ReportDatasetRequest request, CancellationToken cancellationToken) =>
        (await request.Cache.GlucoseAsync(request, cancellationToken), await request.Cache.AnalysisAsync(request, cancellationToken));

    /// <summary>
    /// The target range schedule in force at the range's end (<see cref="RangeAnalyticsReader.ReadScheduleAsync"/>), read
    /// once per run and end (<see cref="ReportRunCache.ScheduleAsync"/>).
    /// </summary>
    private static Task<TargetRangeSchedule?> ScheduleAsync(ReportDatasetRequest request, CancellationToken cancellationToken) =>
        request.Cache.ScheduleAsync(
            request,
            () => request.Services.GetRequiredService<RangeAnalyticsReader>().ReadScheduleAsync(request.To.UtcDateTime, cancellationToken));

    /// <summary>
    /// The person's own target range (<see cref="ScheduleAsync"/>) and the time <paramref name="entries"/> spent against
    /// it (<see cref="RangeAnalyticsReader.PersonalRange"/>), recorded for the audit. Null, and nothing is read, when
    /// there are no readings; null when no schedule is set or it could not be read. For a caller holding
    /// <see cref="Scope.TherapyRead"/> only.
    /// </summary>
    internal static async Task<PersonalRangeRead?> OwnRangeAsync(
        ReportDatasetRequest request, IReadOnlyList<SensorGlucose> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
            return null;

        var schedule = await ScheduleAsync(request, cancellationToken);
        // The schedule is local clock time, so it is placed in the tenant clock's zone.
        var zone = (await request.Cache.ClockAsync(request, cancellationToken)).Zone;
        var own = request.Services.GetRequiredService<RangeAnalyticsReader>().PersonalRange(schedule, entries, zone);
        if (own is not null)
            request.ReadLog.Record(ReportReadCategory.Profiles, 0);
        return own;
    }

    /// <summary>
    /// The insulin delivery figures over the range (<see cref="ReportRunCache.InsulinFiguresAsync"/>), or null when no
    /// insulin or carb record is in it. For a caller holding <see cref="Scope.TreatmentsRead"/> only.
    /// </summary>
    /// <remarks>
    /// The basal schedule is therapy data: it counts toward the basal only for a token that holds
    /// <see cref="Scope.TherapyRead"/>, and a read of it is recorded as a read of the profile. The scheduled and additional
    /// parts of the basal are not served, so the schedule's rates under each temp are not read.
    /// </remarks>
    internal static Task<InsulinDeliveryStatistics?> InsulinAsync(ReportDatasetRequest request, CancellationToken cancellationToken) =>
        request.Cache.InsulinFiguresAsync(request, cancellationToken);

    /// <summary>Time in range, below, above, mean, GMI and CV, where the range has readings.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(IReadOnlyDictionary<string, object?> row, bool useMmol)
    {
        if (row["readings"] is 0)
            return [];
        // The row's glucose is in the display unit already.
        var glucose = ReportFacts.GlucoseFormat(useMmol);
        var unit = ReportFacts.GlucoseUnit(useMmol);
        double? V(string key) => row.GetValueOrDefault(key) as double?;
        ReportText? target = V("targetLow") is { } low && V("targetHigh") is { } high
            ? ReportText.Of($"{new ReportNumber(low, glucose)}-{new ReportNumber(high, glucose)} {unit}")
            : null;
        var facts = new List<ReportFact>
        {
            ReportFacts.Percent("In range", V("timeInRangePercent"), target),
            ReportFacts.Percent("Below range", V("timeBelow")),
            ReportFacts.Percent("Above range", V("timeAbove")),
            ReportFacts.Figure("Mean", V("mean"), unit, glucose),
            ReportFacts.Figure("GMI", V("gmi"), "%", "0.0"),
        };
        if (V("cv") is { } cv)
            facts.Add(ReportFacts.Percent("CV", cv));
        return facts;
    }

    /// <summary>The spread, and with treatments.read the insulin and carbs per day.</summary>
    internal static string SentenceOf(IReadOnlyDictionary<string, object?> row, bool useMmol, bool treatments)
    {
        if (row["readings"] is 0)
            return "No glucose readings in this period.";
        var unit = ReportFacts.GlucoseUnit(useMmol);
        var sd = row.GetValueOrDefault("sd") is double s ? ReportFacts.Number(s, useMmol ? "0.0" : "0") : "–";
        var text = $"Standard deviation {sd} {unit}.";
        if (treatments)
            text += row.GetValueOrDefault("tdd") is double tdd
                ? $" Insulin per day {ReportFacts.Number(tdd)} U"
                    + (row.GetValueOrDefault("basalPercent") is double basal ? $", {ReportFacts.Number(basal, "0")}% of it basal" : "")
                    + (row.GetValueOrDefault("carbsPerDay") is double carbs ? $"; carbs per day {ReportFacts.Number(carbs, "0")} g." : ".")
                    + ScheduleMissingNote(row.GetValueOrDefault(BasalScheduleMissingField.Name))
                : " No insulin or carb records in this period.";
        return text;
    }

    internal static string Summarise(
        IReadOnlyDictionary<string, object?> row,
        DateTimeOffset from,
        DateTimeOffset to,
        bool useMmol,
        IReadOnlyList<string>? omitted = null,
        ReportClock? clock = null)
    {
        var units = useMmol ? "mmol/L" : "mg/dL";
        string F(string key, string format) =>
            row.GetValueOrDefault(key) is IFormattable value ? value.ToString(format, CultureInfo.InvariantCulture) : "no data";
        var glucose = useMmol ? "0.0" : "0";

        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"Glucose statistics from {ReportFacts.Window(from, to, clock)}."),
        };
        if (row["readings"] is 0)
        {
            lines.Add("No glucose readings in this period.");
        }
        else
        {
            lines.Add($"Readings: {F("readings", "0")}.");
            lines.Add($"Time in range ({F("targetLow", glucose)}-{F("targetHigh", glucose)} {units}): {F("timeInRangePercent", "0.#")}%. "
                + $"Below: {F("timeBelow", "0.#")}%. Above: {F("timeAbove", "0.#")}%.");
            lines.Add($"Mean {F("mean", glucose)} {units}, SD {F("sd", glucose)} {units}, CV {F("cv", "0.#")}%.");
            lines.Add($"GMI {F("gmi", "0.0")}%.");
            lines.Add($"Sensor worn {F(CoverageField, "0.#")}% of the period.");
            if (row.ContainsKey(OwnRange.LowField))
                lines.Add(row[OwnRange.LowField] is null
                    ? "Own target range: none set, or it could not be read."
                    : $"Own target range ({F(OwnRange.LowField, glucose)}-{F(OwnRange.HighField, glucose)} {units}"
                        + (row.GetValueOrDefault(OwnRange.VariesField) is "yes" ? ", its widest edges over the day" : "")
                        + $"): in {F("timeInOwnRange", "0.#")}%. Below: {F("timeBelowOwnRange", "0.#")}%. Above: {F("timeAboveOwnRange", "0.#")}%.");
        }

        if (row.ContainsKey("tdd"))
            lines.Add(row["tdd"] is null
                ? "Insulin and carbs: no records in this period."
                : $"Insulin per day {F("tdd", "0.#")} U{(row.GetValueOrDefault("basalPercent") is null ? "" : $", {F("basalPercent", "0")}% of it basal")}. Carbs per day {F("carbsPerDay", "0")} g."
                    + ScheduleMissingNote(row.GetValueOrDefault(BasalScheduleMissingField.Name)));
        if (omitted is { Count: > 0 })
            lines.Add(ReportOmittedField.Line(omitted));
        return string.Join('\n', lines);
    }
}
