using System.Globalization;
using Nocturne.Core.Constants;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Drawing;

namespace Nocturne.Tv.Core.Alerts;

/// <summary>What the field behind a glucose stands for. Its color says it, and a word on it says it too.</summary>
public enum GlucoseField
{
    /// <summary>There is no glucose, or no contact with the site.</summary>
    None,

    /// <summary>The last glucose is too old to go by.</summary>
    Old,

    /// <summary>The site did not say which range it is in.</summary>
    RangeNotKnown,
    VeryLow,
    Low,
    InRange,
    High,
    VeryHigh,
}

/// <summary>The arrow of a trend.</summary>
/// <param name="Degrees">How far it is turned clockwise from straight up.</param>
/// <param name="Count">How many arrows there are: two or three for a fast trend.</param>
public readonly record struct TrendArrow(int Degrees, int Count)
{
    /// <summary>The arrow for a trend as the site names it, or null when it has none.</summary>
    public static TrendArrow? Of(string? direction) => direction switch
    {
        "TripleUp" => new(0, 3),
        "DoubleUp" => new(0, 2),
        "SingleUp" => new(0, 1),
        "FortyFiveUp" => new(45, 1),
        "Flat" => new(90, 1),
        "FortyFiveDown" => new(135, 1),
        "SingleDown" => new(180, 1),
        "DoubleDown" => new(180, 2),
        "TripleDown" => new(180, 3),
        _ => null,
    };
}

/// <summary>The last glucose of someone, for the app's own screen.</summary>
/// <param name="Value">What it was. LOW or HIGH when the sensor could not measure it.</param>
/// <param name="Unit">Its unit, or null when it is not a number.</param>
/// <param name="At">When it was measured, by the clock of the TV.</param>
/// <param name="StaleAfter">How old it may be and still be shown as current.</param>
/// <param name="History">It, and the hours before it.</param>
public sealed record Glucose(string Value, string? Unit, DateTimeOffset At, TimeSpan StaleAfter, GlucoseHistory History)
{
    /// <summary>The range that the site says it is in.</summary>
    public GlucoseField Range { get; init; } = GlucoseField.RangeNotKnown;

    public TrendArrow? Trend { get; init; }

    /// <summary>The trend and the change in words, or null when there is nothing to say.</summary>
    public string? Detail { get; init; }

    /// <summary>The colors that the person who approved the TV chose on the site.</summary>
    public Theme Theme { get; init; } = Theme.Nocturne;

    /// <summary>The insulin, the carbs and the rest of the chart, or null when they were not asked for or did not come.</summary>
    public TreatmentChart? Chart { get; init; }

    /// <summary>Where the site expects the glucose to go, or null when it did not say.</summary>
    public GlucoseForecast? Forecast { get; init; }

    /// <summary>Whether the site lets the TV show them.</summary>
    public bool MayChart { get; init; } = true;

    /// <summary>A glucose without its unit, as the site rounds it.</summary>
    internal static string Number(double mgdl, bool mmol) => Rounded(mgdl, mmol).ToString(mmol ? "F1" : "F0", CultureInfo.InvariantCulture);

    /// <summary>The trend and the change as the web app says them.</summary>
    internal static string? DetailOf(string? direction, double? delta, bool mmol)
    {
        var trend = direction switch
        {
            "TripleUp" => "Rising extremely fast",
            "DoubleUp" => "Rising very fast",
            "SingleUp" => "Rising",
            "FortyFiveUp" => "Rising slowly",
            "Flat" => "Stable",
            "FortyFiveDown" => "Falling slowly",
            "SingleDown" => "Falling",
            "DoubleDown" => "Falling very fast",
            "TripleDown" => "Falling extremely fast",
            "RateOutOfRange" => "Changing too fast to measure",
            "CgmError" => "Sensor error",
            _ => null,
        };
        if (delta is not { } by)
            return trend;
        var rounded = Rounded(by, mmol);
        var change = rounded == 0 ? Number(0, mmol) : (rounded > 0 ? "+" : "") + Number(by, mmol);
        return trend is null ? change : $"{trend}, {change}";
    }

    private static double Rounded(double mgdl, bool mmol)
    {
        // Half goes away from zero, as in the web app.
        var (size, steps) = mmol ? (Math.Abs(mgdl) / GlucoseConstants.MgdlPerMmol, 10) : (Math.Abs(mgdl), 1);
        return Math.Sign(mgdl) * Math.Floor((size * steps) + 0.5) / steps;
    }
}

/// <summary>What the field of someone shows, beside the graph of the last hours.</summary>
/// <param name="Name">Whose it is, or null when the TV follows nobody else.</param>
/// <param name="Field">What the field stands for.</param>
/// <param name="Value">The glucose, or a dash when there is none.</param>
/// <param name="Unit">Its unit, or null when it is not a number.</param>
/// <param name="Trend">Its arrow, or null when it has none or is not current.</param>
/// <param name="State">The range in words, or why there is none.</param>
/// <param name="Detail">The trend and the change in words, or what the TV does about the state. Null when there is nothing to say.</param>
/// <param name="Age">How old the glucose is, or null when there is none.</param>
/// <param name="History">What the graph shows, or null when there is nothing to draw.</param>
public sealed record GlucosePanel(
    string? Name, GlucoseField Field, string Value, string? Unit, TrendArrow? Trend, string State, string? Detail, string? Age,
    GlucoseHistory? History)
{
    private const string Trying = "The TV keeps trying.";

    /// <summary>What the graph shows besides the glucose, or null for the glucose alone.</summary>
    public TreatmentChart? Chart { get; init; }

    /// <summary>Where the glucose is expected to go, or null when nobody said or what it was made from is too old to go by.</summary>
    public GlucoseForecast? Forecast { get; init; }

    /// <summary>The parts of the chart to name in its legend.</summary>
    public IReadOnlyList<ChartPart> Parts =>
        Chart is null ? [] : Forecast is null ? Chart.Parts : [.. Chart.Parts.Append(ChartPart.Forecast).OrderBy(p => p)];

    public static GlucosePanel Of(string? name, Glucose? glucose, bool inContact, DateTimeOffset now)
    {
        if (glucose is null)
            return new GlucosePanel(name, GlucoseField.None, "\u2013", null, null, inContact ? "No reading" : "No connection", inContact ? null : Trying, null, null);
        var age = now - glucose.At;
        // Without contact nobody knows whether it is still so, however new it is.
        if (!inContact || age > glucose.StaleAfter)
        {
            return new GlucosePanel(
                name, GlucoseField.Old, glucose.Value, glucose.Unit, null, inContact ? "Old reading" : "No connection", inContact ? null : Trying, Ago(age), glucose.History)
            { Chart = glucose.Chart };
        }

        return new GlucosePanel(
            name, glucose.Range, glucose.Value, glucose.Unit, glucose.Trend,
            glucose.Range switch
            {
                GlucoseField.VeryLow => "Very low",
                GlucoseField.Low => "Low",
                GlucoseField.InRange => "In range",
                GlucoseField.High => "High",
                GlucoseField.VeryHigh => "Very high",
                _ => "Range not known",
            },
            glucose.Detail, Ago(age), glucose.History)
        {
            Chart = glucose.Chart,
            // A loop that stopped leaves its last forecast behind, while the sensor goes on.
            Forecast = now - glucose.Forecast?.From <= glucose.StaleAfter ? glucose.Forecast : null,
        };
    }

    private static string Ago(TimeSpan age)
    {
        string Number(double value) => ((int)value).ToString(CultureInfo.InvariantCulture);
        return age < TimeSpan.FromMinutes(1) ? "just now"
            : age < TimeSpan.FromHours(1) ? $"{Number(age.TotalMinutes)} min ago"
            : $"{Number(age.TotalHours)} h ago";
    }
}
