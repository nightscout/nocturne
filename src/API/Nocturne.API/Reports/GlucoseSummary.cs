using System.Globalization;
using System.Text;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports;

/// <summary>
/// The full text of a glucose series panel: every figure the chart draws, in words. The figures come from
/// <see cref="IStatisticsService"/>, the calculators the reports use, over the readings statistics use.
/// </summary>
internal static class GlucoseSummary
{
    /// <summary>
    /// The chart's cut-points as the statistics calculators take them: the clinical consensus limits
    /// (54, 70, 180, 250 mg/dL) that <c>ChartThresholdsBuilder</c> sets for every tenant, not the profile
    /// target, which the chart carries apart as <see cref="ChartThresholdsDto.TargetLow"/>/<see cref="ChartThresholdsDto.TargetHigh"/>.
    /// </summary>
    public static GlycemicThresholds Thresholds(ChartThresholdsDto chart)
    {
        var defaults = new GlycemicThresholds();
        double Or(double value, double fallback) => value > 0 ? value : fallback;
        var low = Or(chart.Low, defaults.Low);
        var high = Or(chart.High, defaults.High);
        return new GlycemicThresholds
        {
            VeryLow = Or(chart.VeryLow, defaults.VeryLow),
            Low = low,
            TargetBottom = low,
            TargetTop = high,
            High = high,
            VeryHigh = Or(chart.VeryHigh, defaults.VeryHigh),
        };
    }

    /// <summary>
    /// The text for a panel's glucose: its figures over <paramref name="readings"/>, the readings statistics use, against
    /// the chart's <paramref name="thresholds"/>. <paramref name="omittedFields"/> names the fields left out because the
    /// token cannot read them.
    /// </summary>
    public static string Build(
        ChartThresholdsDto thresholds,
        IReadOnlyCollection<SensorGlucose> readings,
        IStatisticsService statistics,
        bool useMmol,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyList<string>? omittedFields = null,
        ReportClock? clock = null)
    {
        var text = new StringBuilder();
        var units = useMmol ? "mmol/L" : "mg/dL";

        text.Append(CultureInfo.InvariantCulture,
            $"Glucose from {ReportFacts.Window(from, to, clock)}");
        text.Append(".").Append('\n');

        var basic = statistics.CalculateBasicStats(readings);
        if (basic.Count == 0)
        {
            text.Append("No glucose readings in this period.").Append('\n');
        }
        else
        {
            var cuts = Thresholds(thresholds);
            var tir = statistics.CalculateTimeInRange(readings, cuts);
            var below = tir.Percentages.VeryLow + tir.Percentages.Low;
            var above = tir.Percentages.High + tir.Percentages.VeryHigh;

            text.Append(CultureInfo.InvariantCulture, $"Readings: {basic.Count}.").Append('\n');
            text.Append(CultureInfo.InvariantCulture,
                $"Min {Shown(basic.Min, basic.MinOutsideSensorRange, useMmol)}, max {Shown(basic.Max, basic.MaxOutsideSensorRange, useMmol)}, "
                + $"mean {Format(basic.Mean, useMmol)} {units}.").Append('\n');
            text.Append(CultureInfo.InvariantCulture,
                $"Time in range ({Format(cuts.TargetBottom, useMmol)}-{Format(cuts.TargetTop, useMmol)} {units}): "
                + $"{Percent(tir.Percentages.Target)}%. Below: {Percent(below)}%. Above: {Percent(above)}%.").Append('\n');
            text.Append(CultureInfo.InvariantCulture,
                $"Lows (episodes below range): {tir.Episodes.BelowRange}. Highs (episodes above range): {tir.Episodes.AboveRange}.")
                .Append('\n');
            if (EstimateNote(tir) is { } note)
                text.Append(note).Append('\n');
        }

        if (omittedFields is { Count: > 0 })
            text.Append(ReportOmittedField.Line(omittedFields)).Append('\n');

        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// The figures a glucose panel prints (time in range, below, above, mean, lowest, highest), its
    /// sentence (the episodes) and its range line, over the readings <see cref="Build"/> reads.
    /// </summary>
    public static (IReadOnlyList<Reports.ReportFact> Facts, string Sentence, string Context) Facts(
        ChartThresholdsDto thresholds, IReadOnlyCollection<SensorGlucose> readings, IStatisticsService statistics, bool useMmol,
        DateTimeOffset from, DateTimeOffset to, ReportClock? clock = null)
    {
        var basic = statistics.CalculateBasicStats(readings);
        var context = $"{Reports.ReportFacts.Window(from, to, clock)}. {Reports.ReportFacts.Plural(basic.Count, "reading")}.";
        if (basic.Count == 0)
            return ([], "No glucose readings in this period.", context);

        var cuts = Thresholds(thresholds);
        var tir = statistics.CalculateTimeInRange(readings, cuts);
        ReportText range = $"{ReportFacts.GlucoseNumber(cuts.TargetBottom, useMmol)}-{ReportFacts.GlucoseNumber(cuts.TargetTop, useMmol)} {ReportFacts.GlucoseUnit(useMmol)}";
        Reports.ReportFact[] facts =
        [
            Reports.ReportFacts.Percent("In range", Math.Round(tir.Percentages.Target), range),
            Reports.ReportFacts.Percent("Below range", Math.Round(tir.Percentages.VeryLow + tir.Percentages.Low)),
            Reports.ReportFacts.Percent("Above range", Math.Round(tir.Percentages.High + tir.Percentages.VeryHigh)),
            Reports.ReportFacts.Glucose("Mean", basic.Mean, useMmol),
            Extreme("Lowest", basic.Min, basic.MinOutsideSensorRange),
            Extreme("Highest", basic.Max, basic.MaxOutsideSensorRange),
        ];
        var sentence = $"{Reports.ReportFacts.Plural(tir.Episodes.BelowRange, "episode")} below range and {tir.Episodes.AboveRange} above it.";
        return (facts, EstimateNote(tir) is { } note ? $"{sentence} {note}" : sentence, context);

        Reports.ReportFact Extreme(string label, double mgdl, SensorRangeSide? side) =>
            side is { } past ? new(label, ReportText.Words(past.ToShownText())) : Reports.ReportFacts.Glucose(label, mgdl, useMmol);
    }

    /// <summary>A reading's value, or LOW or HIGH for one past the sensor's range.</summary>
    private static string Shown(double mgdl, SensorRangeSide? side, bool useMmol) =>
        side?.ToShownText() ?? Format(mgdl, useMmol);

    /// <summary><see cref="Shown"/> with the unit, which LOW and HIGH take none of.</summary>
    internal static string WithUnit(double mgdl, SensorRangeSide? side, bool useMmol) =>
        side?.ToShownText() ?? $"{Format(mgdl, useMmol)} {ReportFacts.GlucoseUnit(useMmol)}";

    /// <summary>How much of the time the sensor showed LOW or HIGH, which makes the mean an estimate; null when none.</summary>
    private static string? EstimateNote(TimeInRangeMetrics tir) => tir.OutsideSensorRange is { } outside
        ? $"The mean is an estimate: the sensor showed LOW for {Share(outside.BelowPercent)} and HIGH for {Share(outside.AbovePercent)} of the time."
        : null;

    /// <summary>A share that is not zero is never written as zero.</summary>
    private static string Share(double percent) =>
        percent is > 0 and < 1 ? "less than 1%" : $"{Percent(percent)}%";

    internal static string Format(double mgdl, bool useMmol) =>
        ReportFacts.Number(ReportGlucose.Scale(mgdl, useMmol), ReportFacts.GlucoseFormat(useMmol));

    private static string Percent(double percent) =>
        Math.Round(percent).ToString("0", CultureInfo.InvariantCulture);
}
