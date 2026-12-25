using Nocturne.Core.Models;

namespace Nocturne.API.Reports;

/// <summary>
/// The <see cref="SensorRangeShare"/> beside a mean: two fields of its row, which a panel shows only by name, and the
/// sentence that says the figures are an estimate.
/// </summary>
internal static class SensorRangeShareFields
{
    public const string Below = "sensorLowPercent";
    public const string Above = "sensorHighPercent";

    /// <param name="of">What the share is of, as "covered time" or "readings".</param>
    public static IReadOnlyList<ReportField> Of(string of) =>
    [
        Field(Below, "Sensor showed LOW", $"Percent of the {of} for which the sensor showed LOW. The mean and the figures from it are then estimates."),
        Field(Above, "Sensor showed HIGH", $"Percent of the {of} for which the sensor showed HIGH. The mean and the figures from it are then estimates."),
    ];

    private static ReportField Field(string name, string label, string description) =>
        new(name, label, ReportFieldKind.Percent, "%", description, Aggregate: ReportAggregate.Mean) { OnRequest = true };

    /// <summary>Fills the fields of <paramref name="row"/>: 0 where the sensor showed neither, empty where there is no reading.</summary>
    public static void Put(Dictionary<string, object?> row, SensorRangeShare? share, bool anyReading = true)
    {
        row[Below] = anyReading ? Rounded(share?.BelowPercent ?? 0) : null;
        row[Above] = anyReading ? Rounded(share?.AbovePercent ?? 0) : null;
    }

    private static double Rounded(double percent) =>
        percent > 0 ? Math.Max(0.01, ScaledRounding.Round(percent, 2)) : 0;

    /// <summary>The sentence for <paramref name="figure"/>, as "The mean"; null when the sensor showed neither.</summary>
    public static string? Note(SensorRangeShare? share, string figure = "The mean", string of = "the time") => share is null
        ? null
        : $"{figure} is an estimate: the sensor showed LOW for {Percent(share.BelowPercent)} and HIGH for {Percent(share.AbovePercent)} of {of}.";

    /// <summary>A share that is not zero is never written as zero.</summary>
    private static string Percent(double percent) =>
        percent is > 0 and < 1 ? "less than 1%" : $"{ReportFacts.Number(percent, "0")}%";
}
