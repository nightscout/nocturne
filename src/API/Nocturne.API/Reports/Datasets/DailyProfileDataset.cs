using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using static Nocturne.API.Reports.Datasets.LoopAnalysisDatasetRun;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DailyProfileParameters : LoopAnalysisDatasetParameters
{
    public const string Name = "daily_profile";

    [Description("Only these local weekdays. Optional; every day when missing.")]
    [DisplayName("Weekdays")]
    [Length(1, 7)]
    public IReadOnlyList<ReportWeekday>? DayOfWeek { get; init; }

    [JsonIgnore]
    public override IReadOnlyList<ReportWeekday>? Weekdays => DayOfWeek;

    [Description("Only the days that had something, or every other day. Optional; every day when missing.")]
    public ReportDayFilter? Days { get; init; }
}

/// <summary>
/// The Daily profile page (<c>GET /api/v4/loop-analysis/daily-profile</c>) as a dataset: one row
/// per local five-minute slot of the day, every series as the page computes and narrows it.
/// </summary>
internal sealed class DailyProfileDataset : ReportDataset<DailyProfileParameters>
{
    public override string Label => "Daily profile";

    public override string Description => "Glucose percentiles for each five minutes of the day, with basal, insulin on board and carbs on board.";

    public override string RequiredScope => Scope.GlucoseRead;

    private static readonly Dictionary<string, LoopAnalysisSeries> FieldSeries = new()
    {
        ["glucoseP10"] = LoopAnalysisSeries.Glucose,
        ["glucoseP25"] = LoopAnalysisSeries.Glucose,
        ["glucoseP50"] = LoopAnalysisSeries.Glucose,
        ["glucoseP75"] = LoopAnalysisSeries.Glucose,
        ["glucoseP90"] = LoopAnalysisSeries.Glucose,
        ["readings"] = LoopAnalysisSeries.Glucose,
        ["scheduledBasal"] = LoopAnalysisSeries.ScheduledBasal,
        ["deliveredBasal"] = LoopAnalysisSeries.DeliveredBasal,
        ["netLoopCorrection"] = LoopAnalysisSeries.NetLoopCorrection,
        ["iob"] = LoopAnalysisSeries.Iob,
        ["cob"] = LoopAnalysisSeries.Cob,
        ["targetLow"] = LoopAnalysisSeries.Target,
        ["targetHigh"] = LoopAnalysisSeries.Target,
    };

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("minuteOfDay", "Time of day", ReportFieldKind.TimeOfDay, "min", "Start of the slot, minutes after local midnight."),
        new("glucoseP10", "Glucose P10", ReportFieldKind.Number, ReportField.GlucoseUnit, "10th percentile of the slot's readings, pooled across days.", WordField: ReportField.SensorRangeWordOf("glucoseP10"), Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("glucoseP25", "Glucose P25", ReportFieldKind.Number, ReportField.GlucoseUnit, "25th percentile of the slot's readings.", WordField: ReportField.SensorRangeWordOf("glucoseP25"), Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("glucoseP50", "Glucose median", ReportFieldKind.Number, ReportField.GlucoseUnit, "Median of the slot's readings.", WordField: ReportField.SensorRangeWordOf("glucoseP50"),
            Color: ChartColor.GlucoseInRange, GlucoseScale: true, Aggregate: ReportAggregate.Mean),
        new("glucoseP75", "Glucose P75", ReportFieldKind.Number, ReportField.GlucoseUnit, "75th percentile of the slot's readings.", WordField: ReportField.SensorRangeWordOf("glucoseP75"), Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("glucoseP90", "Glucose P90", ReportFieldKind.Number, ReportField.GlucoseUnit, "90th percentile of the slot's readings.", WordField: ReportField.SensorRangeWordOf("glucoseP90"), Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("readings", "Readings", ReportFieldKind.Number, null, "Readings in the slot across the range.", Aggregate: ReportAggregate.Sum),
        new("scheduledBasal", "Scheduled basal", ReportFieldKind.Number, "U/h", "Median scheduled basal, including any override's scale.",
            Scope.TherapyRead, ChartColor.InsulinScheduledBasal, Aggregate: ReportAggregate.Mean, Setting: ReportSetting.Profile),
        new("deliveredBasal", "Delivered basal", ReportFieldKind.Number, "U/h", "Median delivered basal.", Scope.TreatmentsRead, ChartColor.InsulinBasal, Aggregate: ReportAggregate.Mean),
        new("netLoopCorrection", "Net loop correction", ReportFieldKind.Number, "U/h",
            "Mean across days of the algorithm's temp basal above schedule plus its automatic boluses.", Scope.TreatmentsRead, Aggregate: ReportAggregate.Mean,
            Setting: ReportSetting.ProfileRelative),
        new("iob", "IOB median", ReportFieldKind.Number, "U", "Median insulin on board.", Scope.TreatmentsRead, ChartColor.InsulinBolus, Aggregate: ReportAggregate.Mean),
        new("cob", "COB median", ReportFieldKind.Number, "g", "Median carbs on board.", Scope.TreatmentsRead, ChartColor.Carbs, Aggregate: ReportAggregate.Mean),
        new("targetLow", "Target low", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The low edge of the target range in force (a temporary target where one ran), median across days.", Scope.TherapyRead, ChartColor.GlucoseLow, Aggregate: ReportAggregate.Mean, Setting: ReportSetting.Profile),
        new("targetHigh", "Target high", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The high edge of the target range in force, median across days.", Scope.TherapyRead, ChartColor.GlucoseHigh, Aggregate: ReportAggregate.Mean, Setting: ReportSetting.Profile),
        new(ReportField.SentenceField, "Sentence", ReportFieldKind.Category, null,
            "One sentence that states the slot's glucose figures; the chart shows it for the slot under the pointer.", Companion: true),
    ];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Band => new ReportLayerBindings
        {
            X = "minuteOfDay",
            Y = ["glucoseP50"],
            Edges = ["glucoseP10", "glucoseP25", "glucoseP75", "glucoseP90"],
        },
        ReportMark.Line or ReportMark.Area => new ReportLayerBindings { X = "minuteOfDay", Y = ["glucoseP50"] },
        _ => null,
    };

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Band, ReportMark.Line, ReportMark.Area];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override TimeSpan MaxRange => LoopAnalysisDatasetRun.MaxRange;

    public override int PointBudget => 288;

    public override IEnumerable<(string Field, string Message)> Validate(DailyProfileParameters p)
    {
        if (p.ProfileName is { Length: > LoopAnalysisDatasetParameters.MaxProfileNameLength })
            yield return ("profileName", $"Use {LoopAnalysisDatasetParameters.MaxProfileNameLength} characters or fewer.");
        if (p.DayOfWeek is { } days && days.Distinct().Count() != days.Count)
            yield return ("dayOfWeek", "A weekday is named twice.");
        foreach (var error in p.Days?.Validate("days") ?? [])
            yield return error;
    }

    public override async Task<ReportDatasetOutput> RunAsync(DailyProfileParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var dayFilter = parameters.Days;
        if (dayFilter is { NeedsTreatments: true } && !request.HasScope(Scope.TreatmentsRead))
            return DayFilterWithheld("Daily profile", dayFilter);
        var resolved = await ResolveAsync(request, parameters, null, cancellationToken);
        var service = request.Services.GetRequiredService<ILoopAnalysisService>();
        var report = await CallServiceAsync(
            request,
            resolved,
            (filter, zone) => dayFilter is null
                ? service.GetDailyProfileAsync(filter, zone, cancellationToken)
                : service.GetDailyProfileForDaysAsync(filter, zone, dayFilter.ToCondition(), cancellationToken),
            () => new DailyProfileResponse());
        report = Serve(resolved, report, request);

        var useMmol = request.UseMmol;
        var rows = report.Primary.Slots.Select(s =>
        {
            var row = new Dictionary<string, object?>
            {
                ["minuteOfDay"] = s.MinuteOfDay,
                ["glucoseP10"] = Glucose(s.Glucose?.P10, useMmol),
                ["glucoseP25"] = Glucose(s.Glucose?.P25, useMmol),
                ["glucoseP50"] = Glucose(s.Glucose?.P50, useMmol),
                ["glucoseP75"] = Glucose(s.Glucose?.P75, useMmol),
                ["glucoseP90"] = Glucose(s.Glucose?.P90, useMmol),
                ["readings"] = s.Glucose?.N ?? 0,
                ["scheduledBasal"] = Round(s.ScheduledBasal?.P50, 3),
                ["deliveredBasal"] = Round(s.DeliveredBasal?.P50, 3),
                ["netLoopCorrection"] = Round(s.NetLoopCorrection?.Mean, 3),
                ["iob"] = Round(s.Iob?.P50),
                ["cob"] = Round(s.Cob?.P50, 1),
                ["targetLow"] = Glucose(s.TargetLow, useMmol),
                ["targetHigh"] = Glucose(s.TargetHigh, useMmol),
                [ReportField.SentenceField] = $"At {Clock(s.MinuteOfDay)}: {EventResponseDataset.GlucoseSpread(s.Glucose, s.Glucose?.N ?? 0, "reading", useMmol)}",
            };
            GlucoseSummary.PutPercentileWords(row, s.Glucose?.OutsideSensorRange);
            return (IReadOnlyDictionary<string, object?>)row;
        }).ToList();

        var readings = report.Primary.Slots.Sum(s => s.Glucose?.N ?? 0);
        if (readings > 0)
            request.ReadLog.Record(ReportReadCategory.Glucose, readings);
        if (dayFilter is not null && report.Primary.DaySelection is not null)
            RecordDayFilterRead(request.ReadLog, dayFilter, spans: 0, marks: 0);
        if (report.Primary.Days.Count > 0)
        {
            // Categories by the series served; their slot values are aggregates, so no count is given.
            bool Served(params LoopAnalysisSeries[] series) => series.Any(s => !report.WithheldSeries.Contains(s));
            if (Served(LoopAnalysisSeries.DeliveredBasal, LoopAnalysisSeries.NetLoopCorrection, LoopAnalysisSeries.Iob, LoopAnalysisSeries.Cob))
                request.ReadLog.Record(ReportReadCategory.Treatments, 0);
            if (Served(LoopAnalysisSeries.ScheduledBasal, LoopAnalysisSeries.Target))
                request.ReadLog.Record(ReportReadCategory.Profiles, 0);
        }

        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = dayFilter is null ? Summarise(report, useMmol) : $"{dayFilter.Summary(report.Primary.DaySelection)}\n{Summarise(report, useMmol)}",
            Facts = FactsOf(report, useMmol),
            Sentence = NoTimeZone(report, "Daily profile") ?? SentenceOf(report),
            SentenceAbout = NoTimeZone(report, "Daily profile") is null ? SentenceAboutOf(report) : null,
            OtherSentences = NoTimeZone(report, "Daily profile") is null ? [new ReportSentence(PooledSentence, GlucoseFields)] : [],
            SentenceComparesSettings = NoTimeZone(report, "Daily profile") is null && report.Primary.Summary.DeliveredToScheduledRatio is not null
                && report.Primary.Slots.Any(s => s.Glucose is not null),
            Context = dayFilter is null
                ? ContextLine(report, ReportFacts.Plural(readings, "reading"), request.Clock)
                : $"{dayFilter.Summary(report.Primary.DaySelection)} {ContextLine(report, ReportFacts.Plural(readings, "reading"), request.Clock)}",
            Omitted = Omitted(report, FieldSeries),
            Window = Window(report),
            FieldLabels = DayFieldLabels(Fields, dayFilter),
            Name = ReportNames.Of(parameters),
            Days = report.Primary.DaySelection is { } selection ? ReportDayCounts.Of(selection) : null,
        };
    }

    /// <summary>Each number field's label with the days kept, so two layers of one dataset read apart: "Glucose median, days with exercise".</summary>
    internal static IReadOnlyDictionary<string, string>? DayFieldLabels(IEnumerable<ReportField> fields, ReportDayFilter? days) =>
        days is null ? null : fields.Where(f => f.IsNumber && !f.Companion).ToDictionary(f => f.Name, f => $"{f.Label}, {days.Words()}");

    /// <summary>
    /// The read-audit categories that decided which days a filter kept, whether or not it kept any: the
    /// spans and the marked adjustments for exercise, the spans for illness, the carb records for carbs,
    /// the readings and the data exclusions for lows.
    /// </summary>
    internal static IReadOnlyList<string> DayFilterCategories(ReportDayFilter days) => days.Kind switch
    {
        ReportDayKind.Exercise => [ReportReadCategory.Of(StateSpanCategory.Exercise), ReportReadCategory.ExerciseMarks],
        ReportDayKind.Illness => [ReportReadCategory.Of(StateSpanCategory.Illness)],
        ReportDayKind.Carbs => [ReportReadCategory.Treatments],
        _ => [ReportReadCategory.Glucose, ReportReadCategory.Of(StateSpanCategory.DataExclusion)],
    };

    /// <summary>Records <see cref="DayFilterCategories"/> with the spans and marks the filter read, which the other categories do not count.</summary>
    internal static void RecordDayFilterRead(ReportReadLog log, ReportDayFilter days, int spans, int marks)
    {
        foreach (var category in DayFilterCategories(days))
            log.Record(category, category switch
            {
                ReportReadCategory.StateSpans or ReportReadCategory.DataExclusions => spans,
                ReportReadCategory.ExerciseMarks => marks,
                _ => 0,
            });
    }

    /// <summary>The panel of a day filter the token cannot read: no data, never every day.</summary>
    internal static ReportDatasetOutput DayFilterWithheld(string what, ReportDayFilter days)
    {
        var text = $"{what}: not shown. Keeping only {days.Words()} needs the treatments.read scope, which this token does not hold.";
        return new ReportDatasetOutput { Rows = [], Summary = text, Sentence = text };
    }

    /// <summary>Days with data, the highest and lowest median and the widest spread by time of day, and the insulin figures served.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(DailyProfileResponse report, bool useMmol)
    {
        if (report.TimeZoneUnavailableReason is not null)
            return [];
        var range = report.Primary;
        var facts = new List<ReportFact> { ReportFacts.Count("Days with data", range.Summary.DaysWithData).Of(GlucoseFields) };
        var withGlucose = range.Slots.Where(s => s.Glucose is not null).ToList();
        if (withGlucose.Count > 0)
        {
            var highest = withGlucose.MaxBy(s => s.Glucose!.P50)!;
            var lowest = withGlucose.MinBy(s => s.Glucose!.P50)!;
            var widest = withGlucose.MaxBy(s => s.Glucose!.P90 - s.Glucose!.P10)!;
            facts.Add(GlucoseSummary.Fact("Highest median", highest.Glucose!.P50, highest.Glucose.OutsideSensorRange?.P50, useMmol, $"at {Clock(highest.MinuteOfDay)}").Of(GlucoseFields));
            facts.Add(GlucoseSummary.Fact("Lowest median", lowest.Glucose!.P50, lowest.Glucose.OutsideSensorRange?.P50, useMmol, $"at {Clock(lowest.MinuteOfDay)}").Of(GlucoseFields));
            var sides = widest.Glucose!.OutsideSensorRange;
            facts.Add(sides?.P10 is not null || sides?.P90 is not null
                ? new ReportFact("Widest P10 to P90",
                    GlucoseSummary.Between(widest.Glucose.P10, sides.P10, widest.Glucose.P90, sides.P90, useMmol),
                    null, $"at {Clock(widest.MinuteOfDay)}", GlucoseFields)
                : new ReportFact("Widest P10 to P90",
                $"{ReportFacts.GlucoseNumber(widest.Glucose!.P10, useMmol)}-{ReportFacts.GlucoseNumber(widest.Glucose!.P90, useMmol)}",
                ReportFacts.GlucoseUnit(useMmol), $"at {Clock(widest.MinuteOfDay)}", GlucoseFields));
        }
        if (range.Summary.Insulin is { } insulin)
            facts.Add(ReportFacts.Figure("Insulin per day", insulin.Total.P50, "U", note: $"median of {insulin.Total.N} days")
                .Of("deliveredBasal|netLoopCorrection|iob"));
        if (range.Summary.NetLoopCorrectionPerDay is { } perDay)
            facts.Add(ReportFacts.Figure("Net loop correction", perDay, "U/day", "0.##").Of("netLoopCorrection"));
        return facts;
    }

    private const string PooledSentence = "Glucose percentiles in each five-minute slot of the day, pooled across the days.";

    private static readonly string[] GlucoseFields = ["glucoseP10|glucoseP25|glucoseP50|glucoseP75|glucoseP90"];

    /// <summary>The fields <see cref="SentenceOf"/> is about, as it chose its sentence.</summary>
    public override IReadOnlyList<string>? RowSentenceAbout => GlucoseFields;

    internal static IReadOnlyList<string>? SentenceAboutOf(DailyProfileResponse report) =>
        !report.Primary.Slots.Any(s => s.Glucose is not null) ? null
        : report.Primary.Summary.DeliveredToScheduledRatio is not null ? ["deliveredBasal", "scheduledBasal"]
        : GlucoseFields;

    internal static string SentenceOf(DailyProfileResponse report)
    {
        if (!report.Primary.Slots.Any(s => s.Glucose is not null))
            return "No glucose readings in the analyzed time.";
        return report.Primary.Summary.DeliveredToScheduledRatio is { } ratio
            ? $"Delivered basal was {Number(ratio, "0.##")} times the scheduled basal."
            : PooledSentence;
    }

    internal static string Summarise(DailyProfileResponse report, bool useMmol)
    {
        const string what = "Daily profile";
        if (NoTimeZone(report, what) is { } noZone)
            return noZone;

        var lines = new List<string>(Context(report, what));
        var range = report.Primary;
        var summary = range.Summary;
        lines.Add($"Days with data: {summary.DaysWithData}.");

        string Median(LoopAnalysisAggregate glucose) => GlucoseSummary.WithUnit(glucose.P50, glucose.OutsideSensorRange?.P50, useMmol);
        var withGlucose = range.Slots.Where(s => s.Glucose is not null).ToList();
        if (withGlucose.Count > 0)
        {
            var highest = withGlucose.MaxBy(s => s.Glucose!.P50)!;
            var lowest = withGlucose.MinBy(s => s.Glucose!.P50)!;
            lines.Add($"Median glucose is highest at {Clock(highest.MinuteOfDay)} ({Median(highest.Glucose!)}) "
                + $"and lowest at {Clock(lowest.MinuteOfDay)} ({Median(lowest.Glucose!)}).");
            var widest = withGlucose.MaxBy(s => s.Glucose!.P90 - s.Glucose!.P10)!;
            lines.Add($"The spread from P10 to P90 is widest at {Clock(widest.MinuteOfDay)}: {GlucoseSummary.Between(widest.Glucose!.P10, widest.Glucose.OutsideSensorRange?.P10, widest.Glucose.P90, widest.Glucose.OutsideSensorRange?.P90, useMmol)}.");
        }
        else
        {
            lines.Add("No glucose readings in the analyzed time.");
        }

        if (summary.Insulin is { } insulin)
            lines.Add($"Total insulin per day: median {Number(insulin.Total.P50, "0.#")} U over {insulin.Total.N} days.");
        if (summary.NetLoopCorrectionPerDay is { } perDay)
            lines.Add($"Net loop correction: {Number(perDay, "0.##")} U per day"
                + (summary.NetLoopCorrectionTddPercent is { } share ? $", {Number(share, "0.#")}% of total insulin." : "."));
        if (summary.DeliveredToScheduledRatio is { } ratio)
            lines.Add($"Delivered basal was {Number(ratio, "0.##")} times the scheduled basal.");
        return string.Join('\n', lines);
    }
}
