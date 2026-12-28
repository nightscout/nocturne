using System.ComponentModel;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.API.Extensions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports.Datasets;

/// <summary>A pair of periods the comparison report offers, as the web report names them: the later period is B.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportComparisonPreset>))]
internal enum ReportComparisonPreset
{
    [Description("Last 7 days and the 7 days before")]
    [EnumMember(Value = "last7-prior7"), JsonStringEnumMemberName("last7-prior7")]
    Last7Prior7,

    [Description("Last 14 days and the 14 days before")]
    [EnumMember(Value = "last14-prior14"), JsonStringEnumMemberName("last14-prior14")]
    Last14Prior14,

    [Description("Last 30 days and the 30 days before")]
    [EnumMember(Value = "last30-prior30"), JsonStringEnumMemberName("last30-prior30")]
    Last30Prior30,

    [Description("This month and last month")]
    [EnumMember(Value = "thisMonth-lastMonth"), JsonStringEnumMemberName("thisMonth-lastMonth")]
    ThisMonthLastMonth,
}

/// <summary>A period of local days, both ends counted.</summary>
[Description("A period of whole local days: 'from' and 'to', both counted.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportDayPeriod
{
    [Description("The first day, yyyy-MM-dd.")]
    [JsonRequired]
    public DateOnly From { get; init; }

    [Description("The last day, yyyy-MM-dd, counted.")]
    [JsonRequired]
    public DateOnly To { get; init; }

    [Description("The period's name, as the report shows it. Optional; 'Period A' or 'Period B' when missing.")]
    [System.ComponentModel.DataAnnotations.StringLength(ReportSpec.MaxTitleLength)]
    public string? Label { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PeriodComparisonParameters : ReportDatasetParameters
{
    public const string Name = "period_comparison";

    /// <summary>The longest period either side covers.</summary>
    public const int MaxPeriodDays = 90;

    [Description(
        "A pair of periods ending today: last7-prior7, last14-prior14 (the default), last30-prior30 or thisMonth-lastMonth. "
        + "Do not send with 'a' and 'b'.")]
    public ReportComparisonPreset? Preset { get; init; }

    [Description("Period A, the earlier or reference period. Send with 'b', in place of 'preset'.")]
    [DisplayName("Period A")]
    public ReportDayPeriod? A { get; init; }

    [Description("Period B, compared with A. Send with 'a', in place of 'preset'.")]
    [DisplayName("Period B")]
    public ReportDayPeriod? B { get; init; }
}

/// <summary>
/// The web comparison report (<c>/reports/comparison</c>) as a dataset: two periods of local days,
/// each read as that page reads it (the range analysis of <c>GET /api/v4/statistics/range-analytics</c>
/// and, with treatments.read, the insulin delivery figures of <c>insulin-delivery-stats</c>), and one
/// row per figure with both values, the change and whether the change is better or worse.
/// </summary>
/// <remarks>
/// Every number of a row is <see cref="PeriodComparisonCalculator"/>'s. The insulin figures are
/// <see cref="GlucoseStatisticsDataset.InsulinAsync"/>'s, which counts the basal schedule only for a token that reads
/// therapy settings, so the basal figures of a token without it are lower than the endpoint's and say so
/// (<see cref="GlucoseStatisticsDataset.BasalEstimatedField"/>). The dataset adds the words, the grouping and the
/// verdict (<see cref="Figures"/>).
/// </remarks>
internal sealed class PeriodComparisonDataset : ReportDataset<PeriodComparisonParameters>
{
    public override string Label => "Period comparison";

    public override string Description => "Two periods side by side, figure by figure.";

    public override string RequiredScope => Scope.GlucoseRead;

    private const string WordA = "aSensorRange";
    private const string WordB = "bSensorRange";
    internal const string MissingA = "basalScheduleMissingHoursA";
    internal const string MissingB = "basalScheduleMissingHoursB";

    private static readonly IReadOnlyList<ReportField> RowFields =
    [
        new("metric", "Figure key", ReportFieldKind.Category, null, "The figure's key: tirTarget, gmi, cv and so on."),
        new("group", "Group", ReportFieldKind.Category, null, "The group the figure is listed under."),
        new("label", "Figure", ReportFieldKind.Category, null, "The figure's name."),
        new("a", "Period A", ReportFieldKind.Number, null, "The figure over period A, in the row's unit; empty where A has no data, or too little for it.", WordField: WordA),
        new("b", "Period B", ReportFieldKind.Number, null, "The figure over period B, in the row's unit; empty where B has no data, or too little for it.", WordField: WordB),
        new("delta", "Change", ReportFieldKind.Number, null, "B minus A, in the row's unit."),
        new("changePercent", "Change (%)", ReportFieldKind.Number, "%", "The change as a percent of A."),
        new("direction", "Direction", ReportFieldKind.Category, null,
            "up, down or flat: which way B moved from A at the figure's rounding; empty where a side has no value."),
        new("unit", "Unit", ReportFieldKind.Category, null, "The row's unit: %, mg/dL or mmol/L, min, U, g; empty for an index."),
        new("verdict", "Verdict", ReportFieldKind.Category, null,
            "better or worse: whether B's value is better than A's for this figure; empty where neither a rise nor a fall is better, or nothing changed."),
        new("color", "Color", ReportFieldKind.Category, null, "A glucose range's theme color, for the time in each range rows; their bar is drawn in it."),
        GlucoseStatisticsDataset.BasalEstimatedField with { Scope = null },
        ScheduleMissingField(MissingA, "A"),
        ScheduleMissingField(MissingB, "B"),
    ];

    /// <summary><see cref="GlucoseStatisticsDataset.BasalScheduleMissingField"/> of one period.</summary>
    private static ReportField ScheduleMissingField(string name, string period) => GlucoseStatisticsDataset.BasalScheduleMissingField with
    {
        Name = name,
        Label = $"{GlucoseStatisticsDataset.BasalScheduleMissingField.Label}, period {period}",
        Scope = null,
    };

    public override IReadOnlyList<ReportField> Fields => RowFields;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Comparison, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(28);

    /// <summary>The panel's own range is not read; each period is checked against <see cref="PeriodComparisonParameters.MaxPeriodDays"/>.</summary>
    public override TimeSpan MaxRange => TimeSpan.FromDays(PeriodComparisonParameters.MaxPeriodDays);

    public override int PointBudget => 40;

    /// <summary>Each panel reads and analyses two periods, so a report holds at most two.</summary>
    public override int MaxPanelsPerReport => 2;

    public override IEnumerable<(string Field, string Message)> Validate(PeriodComparisonParameters p)
    {
        if (p.Preset is not null && (p.A is not null || p.B is not null))
            yield return ("preset", "Use a preset, or period A and period B, not both.");
        else if ((p.A is null) != (p.B is null))
            yield return (p.A is null ? "a" : "b", "Set period A and period B together, or use a preset.");
        if (p.Preset is { } preset && !Enum.IsDefined(preset))
            yield return ("preset", "Send one of: last7-prior7, last14-prior14, last30-prior30, thisMonth-lastMonth.");
        foreach (var (name, period) in new[] { ("a", p.A), ("b", p.B) })
        {
            if (period is null)
                continue;
            if (period.To < period.From)
                yield return ($"{name}.to", "The last day must not be before the first day.");
            else if (period.To.DayNumber - period.From.DayNumber + 1 > PeriodComparisonParameters.MaxPeriodDays)
                yield return (name, $"A period covers at most {PeriodComparisonParameters.MaxPeriodDays} days.");
            if (period.From.Year < 2000 || period.To.Year > 2999)
                yield return (name, "Send dates from 2000 on.");
            if (period.Label is { Length: > ReportSpec.MaxTitleLength })
                yield return ($"{name}.label", $"Use {ReportSpec.MaxTitleLength} characters or fewer.");
        }
    }

    /// <summary>A period of local days, both ends counted, and its label.</summary>
    internal sealed record Period(string Label, DateOnly From, DateOnly To)
    {
        public int Days => To.DayNumber - From.DayNumber + 1;

        public string Describe(ReportClock? clock = null) => $"{Label}, {(clock ?? ReportClock.Utc).Date(From)} to {(clock ?? ReportClock.Utc).Date(To)}";
    }

    /// <summary>The two periods the parameters name on the calendar whose today is <paramref name="today"/>, as the web report resolves its presets.</summary>
    internal static (Period A, Period B) Periods(PeriodComparisonParameters parameters, DateOnly today)
    {
        if (parameters.A is { } a && parameters.B is { } b)
            return (new Period(Named(a.Label, "Period A"), a.From, a.To), new Period(Named(b.Label, "Period B"), b.From, b.To));

        if (parameters.Preset == ReportComparisonPreset.ThisMonthLastMonth)
        {
            var thisMonth = new DateOnly(today.Year, today.Month, 1);
            return (new Period("Last month", thisMonth.AddMonths(-1), thisMonth.AddDays(-1)), new Period("This month", thisMonth, today));
        }

        var span = parameters.Preset switch
        {
            ReportComparisonPreset.Last7Prior7 => 7,
            ReportComparisonPreset.Last30Prior30 => 30,
            _ => 14,
        };
        var bFrom = today.AddDays(-(span - 1));
        var aTo = bFrom.AddDays(-1);
        return (new Period($"Prior {span} days", aTo.AddDays(-(span - 1)), aTo), new Period($"Last {span} days", bFrom, today));
    }

    private static string Named(string? label, string fallback) => string.IsNullOrWhiteSpace(label) ? fallback : label.Trim();

    /// <summary>Which way a figure is better, or neither.</summary>
    internal enum Better { Neither, Higher, Lower }

    /// <summary>
    /// How one figure of the comparison is shown: its row key, group, words, unit and which way is better. An
    /// <paramref name="Insulin"/> figure is read from insulin and carb records, so it is left out without
    /// <see cref="Scope.TreatmentsRead"/>.
    /// </summary>
    internal sealed record Figure(
        PeriodComparisonMetric Metric,
        string Key,
        string Group,
        string Label,
        string Unit,
        Better Better,
        bool Insulin = false,
        ChartColor? Color = null)
    {
        /// <summary>
        /// What the figure is. A figure with one is also a field of <c>glucose_statistics</c>
        /// (<see cref="GlucoseStatisticsDataset.ComparisonFigures"/>); one without is a figure that dataset has a field
        /// of its own for, or does not serve.
        /// </summary>
        public string? Description { get; init; }

        /// <summary>Whether the figure counts basal insulin, so a period whose basal is not exact makes it not exact.</summary>
        public bool Basal { get; init; }
    }

    internal const string RangesGroup = "Time in each range";

    /// <summary>The figures that say how much data a period holds.</summary>
    internal const string DataQualityGroup = "Data quality";

    internal const string GlucoseUnitToken = "glucose";

    /// <summary>
    /// The figures, in the web report's groups and order; the time in each range rows carry their band's colour.
    /// The own-range figure has a row only where the calculator has one: a caller holding
    /// <see cref="Scope.TherapyRead"/> and a target range schedule.
    /// </summary>
    internal static readonly IReadOnlyList<Figure> Figures =
    [
        new(PeriodComparisonMetric.VeryLowPercent, "veryLow", RangesGroup, "Very low", "%", Better.Lower, Color: ChartColor.GlucoseVeryLow),
        new(PeriodComparisonMetric.LowPercent, "low", RangesGroup, "Low", "%", Better.Lower, Color: ChartColor.GlucoseLow),
        new(PeriodComparisonMetric.TirTarget, "inRange", RangesGroup, "In range", "%", Better.Higher, Color: ChartColor.GlucoseInRange),
        new(PeriodComparisonMetric.HighPercent, "high", RangesGroup, "High", "%", Better.Lower, Color: ChartColor.GlucoseHigh),
        new(PeriodComparisonMetric.VeryHighPercent, "veryHigh", RangesGroup, "Very high", "%", Better.Lower, Color: ChartColor.GlucoseVeryHigh),
        new(PeriodComparisonMetric.PersonalRangePercent, "inOwnRange", RangesGroup, "In own range", "%", Better.Higher),

        new(PeriodComparisonMetric.Gmi, "gmi", "Overview", "GMI", "%", Better.Lower),
        new(PeriodComparisonMetric.Cv, "cv", "Overview", "Variability (CV)", "%", Better.Lower),
        new(PeriodComparisonMetric.Gri, "gri", "Overview", "Glycemia Risk Index", "", Better.Lower)
            { Description = "Glycemia Risk Index: a score from 0 to 100 computed from the percent of time very low, low, high and very high." },
        new(PeriodComparisonMetric.Mean, "mean", "Overview", "Mean glucose", GlucoseUnitToken, Better.Neither),
        new(PeriodComparisonMetric.HyperMinutesPerDay, "highMinutesPerDay", "Overview", "Time high per day", "min", Better.Lower)
            { Description = "Minutes per day with glucose above the consensus range (high and very high), over the days the readings cover." },
        new(PeriodComparisonMetric.HyperEventsPerDay, "highEpisodesPerDay", "Overview", "High episodes per day", "", Better.Lower)
            { Description = "Episodes per day of 15 minutes or more above the consensus range, over the days the readings cover." },
        new(PeriodComparisonMetric.HypoMinutesPerDay, "lowMinutesPerDay", "Overview", "Time low per day", "min", Better.Lower)
            { Description = "Minutes per day with glucose below the consensus range (low and very low), over the days the readings cover." },
        new(PeriodComparisonMetric.HypoEventsPerDay, "lowEpisodesPerDay", "Overview", "Low episodes per day", "", Better.Lower)
            { Description = "Episodes per day of 15 minutes or more below the consensus range, over the days the readings cover." },

        new(PeriodComparisonMetric.Sd, "sd", "Variability and risk", "Standard deviation", GlucoseUnitToken, Better.Lower),
        new(PeriodComparisonMetric.Median, "median", "Variability and risk", "Median glucose", GlucoseUnitToken, Better.Neither)
            { Description = "The median glucose, in the display unit." },
        new(PeriodComparisonMetric.Lbgi, "lbgi", "Variability and risk", "LBGI", "", Better.Lower)
            { Description = "Low blood glucose index: a risk score that grows with how often and how far the readings are low." },
        new(PeriodComparisonMetric.Hbgi, "hbgi", "Variability and risk", "HBGI", "", Better.Lower)
            { Description = "High blood glucose index: a risk score that grows with how often and how far the readings are high." },
        new(PeriodComparisonMetric.Mage, "mage", "Variability and risk", "MAGE", GlucoseUnitToken, Better.Lower)
            { Description = "Mean amplitude of glycemic excursions: the mean size of the glucose swings larger than one standard deviation, in the display unit." },
        new(PeriodComparisonMetric.Conga, "conga", "Variability and risk", "CONGA", GlucoseUnitToken, Better.Lower)
            { Description = "Continuous overlapping net glycemic action: the standard deviation of the differences between readings two hours apart, in the display unit." },
        new(PeriodComparisonMetric.Adrr, "adrr", "Variability and risk", "ADRR", "", Better.Lower)
            { Description = "Average daily risk range: the mean over the days of each day's peak low risk and peak high risk added together." },

        new(PeriodComparisonMetric.InsulinPerDay, "insulinPerDay", "Insulin and carbs", "Total insulin per day", "U", Better.Neither, Insulin: true)
            { Basal = true },
        new(PeriodComparisonMetric.BasalPerDay, "basalPerDay", "Insulin and carbs", "Basal per day", "U", Better.Neither, Insulin: true)
            { Description = "Basal insulin over the range, per day.", Basal = true },
        new(PeriodComparisonMetric.BasalPercent, "basalPercent", "Insulin and carbs", "Basal share of insulin", "%", Better.Neither, Insulin: true)
            { Basal = true },
        new(PeriodComparisonMetric.BolusesPerDay, "bolusesPerDay", "Insulin and carbs", "Manual boluses per day", "", Better.Neither, Insulin: true)
            { Description = "The number of manual boluses over the range, per day." },
        new(PeriodComparisonMetric.CarbsPerDay, "carbsPerDay", "Insulin and carbs", "Carbs per day", "g", Better.Neither, Insulin: true),
        new(PeriodComparisonMetric.Icr, "icr", "Insulin and carbs", "Carb ratio", "g/U", Better.Neither, Insulin: true)
            { Description = "Carb ratio as dosed: grams of carbs in the meals given a manual bolus, per unit of the boluses given with those meals." },

        new(PeriodComparisonMetric.CgmActivePercent, "cgmActivePercent", DataQualityGroup, "CGM active time", "%", Better.Higher),
        new(PeriodComparisonMetric.DaysWithData, "daysWithData", DataQualityGroup, "Days with data", "", Better.Neither)
            { Description = "The number of days in the range with glucose readings." },
        new(PeriodComparisonMetric.ReadingsPerDay, "readingsPerDay", DataQualityGroup, "Readings per day", "", Better.Neither)
            { Description = "Glucose readings per day, over the days with readings." },
    ];

    public override async Task<ReportDatasetOutput> RunAsync(PeriodComparisonParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var clock = await request.Cache.ClockAsync(request, cancellationToken);
        var zone = clock.Zone ?? TimeZoneInfo.Utc;
        var now = request.Now ?? request.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var (a, b) = Periods(parameters, today);
        var window = WindowOf(a, b, zone);
        var labels = new Dictionary<string, string> { ["a"] = a.Label, ["b"] = b.Label };
        var dates = request.Clock;
        var context = $"{a.Label}: {dates.Date(a.From)} to {dates.Date(a.To)}. {b.Label}: {dates.Date(b.From)} to {dates.Date(b.To)}. Local days.";

        if (request.HistoryClamped)
            return new ReportDatasetOutput
            {
                Rows = [],
                Summary = Head(a, b, clock.Zone is null) + "\nNot compared: this token reads only the last 24 hours, so it cannot read either period whole.",
                Window = window,
                Periods = [],
                FieldLabels = labels,
                Context = context,
            };

        var treatments = request.HasScope(Scope.TreatmentsRead);
        var (periodA, periodB) = (await FiguresAsync(request, a, zone, cancellationToken), await FiguresAsync(request, b, zone, cancellationToken));
        var comparison = PeriodComparisonCalculator.Build(periodA, periodB, request.UseMmol ? GlucoseUnit.Mmol : GlucoseUnit.MgDl);
        var rows = Rows(comparison, treatments, periodA.Insulin, periodB.Insulin);
        var estimates = new[]
        {
            SensorRangeShareFields.Note(comparison.PeriodA.OutsideSensorRange, "The mean of A"),
            SensorRangeShareFields.Note(comparison.PeriodB.OutsideSensorRange, "The mean of B"),
        }.OfType<string>().ToList();

        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = Summarise(a, b, rows, comparison.PeriodA.HasData, comparison.PeriodB.HasData, treatments, clock.Zone is null)
                + string.Concat(estimates.Select(e => "\n" + e)),
            Facts = FactsOf(rows),
            Sentence = $"A is {a.Describe(dates)}; B is {b.Describe(dates)}."
                + (treatments ? "" : " Insulin and carb figures need the treatments.read scope, which this token does not hold.")
                + string.Concat(estimates.Select(e => " " + e)),
            Context = context,
            Window = window,
            Periods = [WindowOf(a, a, zone), WindowOf(b, b, zone)],
            FieldLabels = labels,
            LinkQuery = LinkQueryOf(parameters, a, b),
        };
    }

    /// <summary>From the earlier period's first day to the later period's last, whichever order A and B are in.</summary>
    internal static ReportWindow WindowOf(Period a, Period b, TimeZoneInfo zone)
    {
        var from = TimeBounds.Earlier(a.From, b.From);
        var to = TimeBounds.Later(a.To, b.To);
        return new ReportWindow(Start(from, zone).ToUnixTimeMilliseconds(), Start(to.AddDays(1), zone).ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// The web comparison page's query: a preset by its name, so the page writes its own (translated)
    /// period names; dates only for periods the caller named.
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, string?>> LinkQueryOf(PeriodComparisonParameters parameters, Period a, Period b)
    {
        if (parameters.A is null)
            return [new("preset", PresetName(parameters.Preset ?? ReportComparisonPreset.Last14Prior14))];
        string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return
        [
            new("preset", "custom"),
            new("aFrom", Day(a.From)), new("aTo", Day(a.To)), new("aLabel", a.Label),
            new("bFrom", Day(b.From)), new("bTo", Day(b.To)), new("bLabel", b.Label),
        ];
    }

    internal static string PresetName(ReportComparisonPreset preset) => preset switch
    {
        ReportComparisonPreset.Last7Prior7 => "last7-prior7",
        ReportComparisonPreset.Last30Prior30 => "last30-prior30",
        ReportComparisonPreset.ThisMonthLastMonth => "thisMonth-lastMonth",
        _ => "last14-prior14",
    };

    private static DateTimeOffset Start(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(local) ? local.AddHours(1) : local, zone), TimeSpan.Zero);
    }

    /// <summary>
    /// A period read as the comparison report reads it: the range analysis over its local days, the time in the
    /// person's own range where the token reads therapy settings, and the insulin figures where it reads treatments.
    /// </summary>
    private static async Task<PeriodComparisonCalculator.PeriodFigures> FiguresAsync(
        ReportDatasetRequest request, Period period, TimeZoneInfo zone, CancellationToken ct)
    {
        var side = request with { From = Start(period.From, zone), To = Start(period.To.AddDays(1), zone) };
        var (entries, analysis) = await GlucoseStatisticsDataset.AnalyseAsync(side, ct);
        var own = side.HasScope(Scope.TherapyRead) ? await GlucoseStatisticsDataset.OwnRangeAsync(side, entries, ct) : null;
        var insulin = side.HasScope(Scope.TreatmentsRead) ? await GlucoseStatisticsDataset.InsulinAsync(side, ct) : null;
        return new(
            new ReportAnalysisResult { Analysis = analysis, PersonalRange = own?.Time },
            insulin ?? new InsulinDeliveryStatistics());
    }

    /// <summary>JSON has no number for a figure the analysis could not compute, so its cell is empty.</summary>
    internal static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;

    /// <summary>
    /// One row per figure the calculator compared, insulin figures only for a token that reads treatments. The
    /// percent change is rounded to one decimal for the cell. A figure that counts basal says whether the basal of
    /// either period is not exact, and the hours each leaves out.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows(
        PeriodComparison comparison, bool treatments, InsulinDeliveryStatistics insulinA, InsulinDeliveryStatistics insulinB)
    {
        var compared = comparison.Metrics.ToDictionary(m => m.Metric);
        var glucoseUnit = comparison.Units == GlucoseUnit.Mmol ? "mmol/L" : "mg/dL";
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        foreach (var figure in Figures)
        {
            if (figure.Insulin && !treatments)
                continue;
            if (!compared.TryGetValue(figure.Metric, out var metric))
                continue;

            var delta = Finite(metric.Delta);
            double? change = Finite(metric.PercentChange) is { } percent ? ScaledRounding.Round(percent, 1) : null;
            var verdict = delta is { } d && d != 0 && figure.Better != Better.Neither
                ? (d > 0) == (figure.Better == Better.Higher) ? "better" : "worse"
                : null;

            rows.Add(new Dictionary<string, object?>
            {
                ["metric"] = figure.Key,
                ["group"] = figure.Group,
                ["label"] = figure.Label,
                ["a"] = Finite(metric.ValueA),
                ["b"] = Finite(metric.ValueB),
                [WordA] = metric.ValueAOutsideSensorRange?.ToShownText(),
                [WordB] = metric.ValueBOutsideSensorRange?.ToShownText(),
                ["delta"] = delta,
                ["changePercent"] = change,
                ["direction"] = delta switch { null => null, 0 => "flat", > 0 => "up", _ => "down" },
                ["unit"] = figure.Unit == GlucoseUnitToken ? glucoseUnit : figure.Unit,
                ["verdict"] = verdict,
                ["color"] = figure.Color,
                [GlucoseStatisticsDataset.BasalEstimatedField.Name] = figure.Basal ? insulinA.IsBasalEstimated || insulinB.IsBasalEstimated : null,
                [MissingA] = figure.Basal ? GlucoseStatisticsDataset.ScheduleMissingHours(insulinA.BasalScheduleMissingHours, insulinA.BasalScheduleWithheldHours) : null,
                [MissingB] = figure.Basal ? GlucoseStatisticsDataset.ScheduleMissingHours(insulinB.BasalScheduleMissingHours, insulinB.BasalScheduleWithheldHours) : null,
            });
        }
        return rows;
    }

    /// <summary>The headline figures as "A to B", the change as the note.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows) =>
    [
        .. new[] { "inRange", "veryLow", "low", "gmi", "cv", "mean" }
            .Select(key => rows.FirstOrDefault(r => (string?)r["metric"] == key))
            .OfType<IReadOnlyDictionary<string, object?>>()
            .Where(r => r["a"] is not null || r["b"] is not null)
            .Select(r =>
            {
                var unit = (string?)r["unit"] is { Length: > 0 } u ? u : null;
                // A glucose value has the places every other glucose value of the report has.
                var format = unit == ReportFacts.GlucoseUnit(true) ? ReportFacts.GlucoseFormat(true) : "0.##";
                ReportNumber F(object? v) => new(v is double d ? d : double.NaN, format);
                var note = r["delta"] is double delta
                    ? ReportText.Of($"{F(delta) with { Signed = true }}{(unit == "%" ? " points" : unit is null ? "" : " " + unit)}{(r["verdict"] is string v ? ", " + v : "")}")
                    : null;
                return new ReportFact((string)r["label"]!, $"{F(r["a"])} to {F(r["b"])}", unit, note);
            }),
    ];

    private static string Head(Period a, Period b, bool utc) =>
        $"Period comparison: A is {a.Describe()} ({a.Days} days); B is {b.Describe()} ({b.Days} days)"
        + (utc ? ", in UTC days: the tenant has no time zone set." : ", in the tenant's local days.");

    internal static string Summarise(
        Period a,
        Period b,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        bool aReadings,
        bool bReadings,
        bool treatments,
        bool utc)
    {
        var lines = new List<string> { Head(a, b, utc) };
        if (!aReadings)
            lines.Add("Period A has no glucose readings.");
        if (!bReadings)
            lines.Add("Period B has no glucose readings.");

        string F(object? value) => value is double d ? d.ToString("0.##", CultureInfo.InvariantCulture) : "no data";
        foreach (var row in rows)
        {
            if (row["a"] is null && row["b"] is null)
                continue;
            var unit = row["unit"] is string { Length: > 0 } u ? (u == "%" ? "%" : " " + u) : "";
            string Side(string key, string word) =>
                row.GetValueOrDefault(word) as string ?? F(row[key]) + (row[key] is null ? "" : unit);
            var change = row["delta"] is double d
                ? $" (change {(d > 0 ? "+" : "")}{F(d)}{unit}{(row["verdict"] is string v ? $", {v}" : "")})"
                : "";
            lines.Add($"{row["label"]}: {Side("a", WordA)} in A, {Side("b", WordB)} in B{change}."
                + GlucoseStatisticsDataset.ScheduleMissingNote(row.GetValueOrDefault(MissingA), " in A")
                + GlucoseStatisticsDataset.ScheduleMissingNote(row.GetValueOrDefault(MissingB), " in B"));
        }
        if (!treatments)
            lines.Add("Insulin and carb figures are not shown: they need the treatments.read scope, which this token does not hold.");
        return string.Join('\n', lines);
    }
}
