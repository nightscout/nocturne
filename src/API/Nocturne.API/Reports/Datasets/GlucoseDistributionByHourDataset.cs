using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using static Nocturne.API.Reports.Datasets.LoopAnalysisDatasetRun;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GlucoseDistributionByHourParameters : ReportDatasetParameters
{
    public const string Name = "glucose_distribution_by_hour";

    [Description("Only readings on these local weekdays. Optional; every day when missing.")]
    [DisplayName("Weekdays")]
    [Length(1, 7)]
    public IReadOnlyList<ReportWeekday>? DayOfWeek { get; init; }
}

/// <summary>
/// The hourly distribution the Glucose distribution report draws
/// (<c>ReportAnalysisResult.AveragedStats</c>, from <see cref="IStatisticsService.CalculateAveragedStats"/>
/// over the canonical stream in the tenant zone): one row per local hour with its percentiles and
/// the share of time in each glucose range.
/// </summary>
internal sealed class GlucoseDistributionByHourDataset : ReportDataset<GlucoseDistributionByHourParameters>
{
    public override string Label => "Glucose by hour of day";

    public override string Description => "Glucose percentiles and the time in each range for each hour of the day.";

    public override string RequiredScope => Scope.GlucoseRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("hour", "Hour", ReportFieldKind.TimeOfDay, "min", "Start of the local hour, minutes after midnight."),
        new("glucoseP5", "Glucose P5", ReportFieldKind.Number, ReportField.GlucoseUnit, "5th percentile of the hour's readings.", WordField: "glucoseP5SensorRange", Aggregate: ReportAggregate.Mean),
        new("glucoseP10", "Glucose P10", ReportFieldKind.Number, ReportField.GlucoseUnit, "10th percentile of the hour's readings.", WordField: "glucoseP10SensorRange", Aggregate: ReportAggregate.Mean),
        new("glucoseP25", "Glucose P25", ReportFieldKind.Number, ReportField.GlucoseUnit, "25th percentile of the hour's readings.", WordField: "glucoseP25SensorRange", Aggregate: ReportAggregate.Mean),
        new("glucoseP50", "Glucose median", ReportFieldKind.Number, ReportField.GlucoseUnit, "Median of the hour's readings.",
            Color: ChartColor.GlucoseInRange, GlucoseScale: true, WordField: "glucoseP50SensorRange", Aggregate: ReportAggregate.Mean),
        new("glucoseP75", "Glucose P75", ReportFieldKind.Number, ReportField.GlucoseUnit, "75th percentile of the hour's readings.", WordField: "glucoseP75SensorRange", Aggregate: ReportAggregate.Mean),
        new("glucoseP90", "Glucose P90", ReportFieldKind.Number, ReportField.GlucoseUnit, "90th percentile of the hour's readings.", WordField: "glucoseP90SensorRange", Aggregate: ReportAggregate.Mean),
        new("glucoseP95", "Glucose P95", ReportFieldKind.Number, ReportField.GlucoseUnit, "95th percentile of the hour's readings.", WordField: "glucoseP95SensorRange", Aggregate: ReportAggregate.Mean),
        new("mean", "Mean", ReportFieldKind.Number, ReportField.GlucoseUnit, "Mean of the hour's readings.", Aggregate: ReportAggregate.Mean),
        new("readings", "Readings", ReportFieldKind.Number, null, "Readings in the hour across the range.", Aggregate: ReportAggregate.Sum),
        new("days", "Days", ReportFieldKind.Number, null, "Local days with a reading in the hour.", Aggregate: ReportAggregate.Max),
        new("veryLow", "Very low", ReportFieldKind.Percent, "%", "Percent of the hour's covered time very low.", Color: ChartColor.GlucoseVeryLow, Aggregate: ReportAggregate.Mean),
        new("low", "Low", ReportFieldKind.Percent, "%", "Percent of the hour's covered time low.", Color: ChartColor.GlucoseLow, Aggregate: ReportAggregate.Mean),
        new("tightRange", "Tight range", ReportFieldKind.Percent, "%", "Percent of the hour's covered time in the tight range.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("aboveTightRange", "Above tight range", ReportFieldKind.Percent, "%", "Percent of the hour's covered time above the tight range but in range.", Aggregate: ReportAggregate.Mean),
        new("high", "High", ReportFieldKind.Percent, "%", "Percent of the hour's covered time high.", Color: ChartColor.GlucoseHigh, Aggregate: ReportAggregate.Mean),
        new("veryHigh", "Very high", ReportFieldKind.Percent, "%", "Percent of the hour's covered time very high.", Color: ChartColor.GlucoseVeryHigh, Aggregate: ReportAggregate.Mean),
        new("targetLow", "Consensus target range low", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The lower limit of the in-range band, 70 mg/dL (3.9 mmol/L), the clinical consensus limit the reports use, the same every hour: an AGP shades the range behind its bands. Not the user's profile target.",
            Color: ChartColor.MutedForeground, Aggregate: ReportAggregate.Mean, Setting: ReportSetting.FixedLimit) { OnRequest = true },
        new("targetHigh", "Consensus target range high", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The upper limit of the in-range band, 180 mg/dL (10.0 mmol/L), the clinical consensus limit the reports use, the same every hour. Not the user's profile target.",
            Color: ChartColor.MutedForeground, Aggregate: ReportAggregate.Mean, Setting: ReportSetting.FixedLimit) { OnRequest = true },
        .. SensorRangeShareFields.Of("hour's covered time"),
        new(ReportField.SentenceField, "Sentence", ReportFieldKind.Category, null,
            "One sentence that states the hour's glucose figures; the chart shows it for the hour under the pointer.", Companion: true),
    ];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Band => new ReportLayerBindings
        {
            X = "hour",
            Y = ["glucoseP50"],
            Edges = ["glucoseP10", "glucoseP25", "glucoseP75", "glucoseP90"],
        },
        ReportMark.Line => new ReportLayerBindings { X = "hour", Y = ["glucoseP50"] },
        ReportMark.Bars => new ReportLayerBindings { X = "hour", Y = ["veryLow", "low", "tightRange", "aboveTightRange", "high", "veryHigh"], Stacked = true },
        _ => null,
    };

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Band, ReportMark.Line, ReportMark.Bars];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override int PointBudget => 24;

    public override IEnumerable<(string Field, string Message)> Validate(GlucoseDistributionByHourParameters parameters)
    {
        if (parameters.DayOfWeek is { } days && days.Distinct().Count() != days.Count)
            yield return ("dayOfWeek", "A weekday is named twice.");
    }

    public override async Task<ReportDatasetOutput> RunAsync(GlucoseDistributionByHourParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var services = request.Services;
        var entries = await request.Cache.GlucoseAsync(request, cancellationToken);
        var clock = await request.Cache.ClockAsync(request, cancellationToken);
        if (parameters.DayOfWeek is { Count: > 0 } weekdays)
        {
            var days = weekdays.Select(d => d.ToDayOfWeek()).ToHashSet();
            var zone = clock.Zone ?? TimeZoneInfo.Utc;
            entries = [.. entries.Where(e => days.Contains(TimeZoneInfo.ConvertTimeFromUtc(e.Timestamp, zone).DayOfWeek))];
        }
        var hours = services.GetRequiredService<IStatisticsService>().CalculateAveragedStats(entries, clock.Zone).ToList();

        var useMmol = request.UseMmol;
        var consensus = ReportThresholds.Of(null, useMmol);
        var rows = hours.Select(h =>
        {
            var any = h.Count > 0;
            double? G(double mgdl) => any ? Glucose(mgdl, useMmol) : null;
            double? P(double percent) => any ? percent : null;
            var sides = h.Percentiles.OutsideSensorRange;
            var row = new Dictionary<string, object?>
            {
                ["hour"] = h.Hour * 60,
                ["glucoseP5"] = G(h.Percentiles.P5),
                ["glucoseP5SensorRange"] = sides?.P5?.ToShownText(),
                ["glucoseP10"] = G(h.Percentiles.P10),
                ["glucoseP10SensorRange"] = sides?.P10?.ToShownText(),
                ["glucoseP25"] = G(h.Percentiles.P25),
                ["glucoseP25SensorRange"] = sides?.P25?.ToShownText(),
                ["glucoseP50"] = G(h.Percentiles.P50),
                ["glucoseP50SensorRange"] = sides?.P50?.ToShownText(),
                ["glucoseP75"] = G(h.Percentiles.P75),
                ["glucoseP75SensorRange"] = sides?.P75?.ToShownText(),
                ["glucoseP90"] = G(h.Percentiles.P90),
                ["glucoseP90SensorRange"] = sides?.P90?.ToShownText(),
                ["glucoseP95"] = G(h.Percentiles.P95),
                ["glucoseP95SensorRange"] = sides?.P95?.ToShownText(),
                ["mean"] = G(h.Mean),
                ["readings"] = h.Count,
                ["days"] = h.DayCount,
                ["veryLow"] = P(h.TimeInRange.VeryLow),
                ["low"] = P(h.TimeInRange.Low),
                ["tightRange"] = P(h.TimeInRange.TightTarget),
                ["aboveTightRange"] = P(h.TimeInRange.AboveTightTarget),
                ["high"] = P(h.TimeInRange.High),
                ["veryHigh"] = P(h.TimeInRange.VeryHigh),
                ["targetLow"] = consensus.Low,
                ["targetHigh"] = consensus.High,
                [ReportField.SentenceField] = HourSentence(h),
            };
            SensorRangeShareFields.Put(row, h.OutsideSensorRange, any);
            return (IReadOnlyDictionary<string, object?>)row;
        }).ToList();

        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = Summarise(hours, request.From, request.To, clock.Zone is null, useMmol, request.Clock with { Zone = clock.Zone }),
            Facts = FactsOf(hours, useMmol),
            Sentence = SentenceOf(hours, clock.Zone is null),
            Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(hours.Sum(h => h.Count), "reading")}.",
        };
    }

    /// <summary>The hours with the highest and lowest median, and the most time above and below range.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(IReadOnlyList<AveragedStats> hours, bool useMmol)
    {
        var withData = hours.Where(h => h.Count > 0).ToList();
        if (withData.Count == 0)
            return [];
        ReportText From(int hour) => $"from {Clock(hour * 60)}";
        var highest = withData.MaxBy(h => h.Percentiles.P50)!;
        var lowest = withData.MinBy(h => h.Percentiles.P50)!;
        var above = withData.MaxBy(h => h.TimeInRange.High + h.TimeInRange.VeryHigh)!;
        var below = withData.MaxBy(h => h.TimeInRange.VeryLow + h.TimeInRange.Low)!;
        return
        [
            GlucoseSummary.Fact("Highest median", highest.Percentiles.P50, highest.Percentiles.OutsideSensorRange?.P50, useMmol, From(highest.Hour)).Of(GlucoseFields),
            GlucoseSummary.Fact("Lowest median", lowest.Percentiles.P50, lowest.Percentiles.OutsideSensorRange?.P50, useMmol, From(lowest.Hour)).Of(GlucoseFields),
            ReportFacts.Percent("Most above range", above.TimeInRange.High + above.TimeInRange.VeryHigh, From(above.Hour)).Of("high|veryHigh"),
            ReportFacts.Percent("Most below range", below.TimeInRange.VeryLow + below.TimeInRange.Low,
                below.TimeInRange.VeryLow + below.TimeInRange.Low > 0 ? From(below.Hour) : ReportText.Words("in no hour")).Of("low|veryLow"),
        ];
    }

    /// <summary>The fields of the hour's glucose: a median, a percentile or the mean.</summary>
    private const string GlucoseFields = "glucoseP5|glucoseP10|glucoseP25|glucoseP50|glucoseP75|glucoseP90|glucoseP95|mean";

    public override IReadOnlyList<string>? RowSentenceAbout => [GlucoseFields];

    internal static string SentenceOf(IReadOnlyList<AveragedStats> hours, bool utc)
    {
        var withData = hours.Count(h => h.Count > 0);
        if (withData == 0)
            return "No glucose readings in this period.";
        return $"Readings in {withData} of 24 hours, " + (utc ? "in UTC hours: the tenant has no time zone set." : "in the tenant's local hours.");
    }

    /// <summary>
    /// "From 07:00 to 08:00: 168 readings on 14 days." The sentence is drawn only beside a glucose field
    /// (<see cref="RowSentenceAbout"/>), whose values the tooltip already lists, so it states what they do not.
    /// </summary>
    internal static string HourSentence(AveragedStats hour)
    {
        var head = $"From {Clock(hour.Hour * 60)} to {Clock((hour.Hour + 1) % 24 * 60)}";
        if (hour.Count == 0)
            return $"{head}: no readings.";
        return $"{head}: {hour.Count} {(hour.Count == 1 ? "reading" : "readings")} on {hour.DayCount} {(hour.DayCount == 1 ? "day" : "days")}."
            + (SensorRangeShareFields.Note(hour.OutsideSensorRange) is { } note ? " " + note : "");
    }

    internal static string Summarise(IReadOnlyList<AveragedStats> hours, DateTimeOffset from, DateTimeOffset to, bool utc, bool useMmol, ReportClock? clock = null)
    {
        var head = string.Create(CultureInfo.InvariantCulture,
            $"Glucose by hour of day from {ReportFacts.Window(from, to, clock)}{(utc ? ", hours in UTC: the tenant has no time zone set." : ", hours in the tenant's time zone.")}");
        var withData = hours.Where(h => h.Count > 0).ToList();
        if (withData.Count == 0)
            return head + "\nNo glucose readings in this period.";

        string Median(AveragedStats hour) => GlucoseSummary.WithUnit(hour.Percentiles.P50, hour.Percentiles.OutsideSensorRange?.P50, useMmol);
        string H(int hour) => Clock(hour * 60);
        var highest = withData.MaxBy(h => h.Percentiles.P50)!;
        var lowest = withData.MinBy(h => h.Percentiles.P50)!;
        var mostBelow = withData.MaxBy(h => h.TimeInRange.VeryLow + h.TimeInRange.Low)!;
        var mostAbove = withData.MaxBy(h => h.TimeInRange.High + h.TimeInRange.VeryHigh)!;

        var lines = new List<string>
        {
            head,
            $"Readings: {withData.Sum(h => h.Count)}, in {withData.Count} of 24 hours.",
            $"Median glucose is highest in the hour from {H(highest.Hour)} ({Median(highest)}) and lowest from {H(lowest.Hour)} ({Median(lowest)}).",
            $"Most time above range: the hour from {H(mostAbove.Hour)} ({Number(mostAbove.TimeInRange.High + mostAbove.TimeInRange.VeryHigh, "0.#")}%).",
        };
        var below = mostBelow.TimeInRange.VeryLow + mostBelow.TimeInRange.Low;
        lines.Add(below > 0
            ? $"Most time below range: the hour from {H(mostBelow.Hour)} ({Number(below, "0.#")}%)."
            : "No time below range in any hour.");
        return string.Join('\n', lines);
    }
}
