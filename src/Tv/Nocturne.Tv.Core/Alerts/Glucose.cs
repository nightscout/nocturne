using System.Globalization;
using Nocturne.Core.Constants;

namespace Nocturne.Tv.Core.Alerts;

/// <summary>The last glucose of someone, for the app's own screen.</summary>
/// <param name="Value">What it was, with its unit. LOW or HIGH when the sensor could not measure it.</param>
/// <param name="At">When it was measured, by the clock of the TV.</param>
/// <param name="StaleAfter">How old it may be and still be shown as current.</param>
public sealed record Glucose(string Value, DateTimeOffset At, TimeSpan StaleAfter)
{
    /// <summary>The value and its age, or null when it is too old to show.</summary>
    public string? Text(DateTimeOffset now)
    {
        var age = now - At;
        if (age > StaleAfter)
            return null;
        return age < TimeSpan.FromMinutes(1)
            ? $"{Value}, just now"
            : $"{Value}, {((int)age.TotalMinutes).ToString(CultureInfo.InvariantCulture)} min ago";
    }

    /// <summary>A number with its unit and an arrow for its trend, when there is one.</summary>
    /// <param name="mgdl">The glucose in mg/dL.</param>
    /// <param name="mmol">Whether to show it in mmol/L.</param>
    /// <param name="direction">The trend as the site names it.</param>
    public static string Format(double mgdl, bool mmol, string? direction)
    {
        var number = mmol
            ? (Math.Floor(mgdl / GlucoseConstants.MgdlPerMmol * 10 + 0.5) / 10).ToString("F1", CultureInfo.InvariantCulture) + " mmol/L"
            : Math.Floor(mgdl + 0.5).ToString("F0", CultureInfo.InvariantCulture) + " mg/dL";
        // The usual diagonal arrows are pictures in the font of the TV.
        return direction switch
        {
            "TripleUp" or "DoubleUp" => number + " \u2191\u2191",
            "SingleUp" => number + " \u2191",
            "FortyFiveUp" => number + " \u279A",
            "Flat" => number + " \u2192",
            "FortyFiveDown" => number + " \u2798",
            "SingleDown" => number + " \u2193",
            "TripleDown" or "DoubleDown" => number + " \u2193\u2193",
            _ => number,
        };
    }
}
