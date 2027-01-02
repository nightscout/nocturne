using System.Text.RegularExpressions;
using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Speech;

/// <summary>Turns what the screen shows into words that sound right.</summary>
internal static class Words
{
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    private static readonly Regex Age = new(@"\b(\d+) (min|h) ago\b", Options);

    /// <summary>Puts sentences after each other, without those there are none of.</summary>
    public static string Join(params string?[] sentences) =>
        string.Join(" ", sentences.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.TrimEnd()).Select(s => s.Last() is '.' or '?' or '!' ? s : s + "."));

    /// <summary>"5 min ago" in whole words.</summary>
    public static string WithAge(string text) => Age.Replace(text, m =>
        $"{m.Groups[1].Value} {(m.Groups[2].Value == "h" ? "hour" : "minute")}{(m.Groups[1].Value == "1" ? "" : "s")} ago");

    /// <summary>The signs of a code one by one, as nobody can enter it from the word it would be read as.</summary>
    public static string Spelled(string code) => string.Join(", ", code.Where(char.IsLetterOrDigit));

    /// <summary>The glucose of someone. The name comes first, so that nobody takes it for that of another.</summary>
    public static string Of(GlucosePanel panel) =>
        Join(InShort(panel), panel.Detail is null ? null : ChangeOf(panel.Detail), panel.Age is null ? null : WithAge(panel.Age));

    /// <summary>The glucose without its trend and its age.</summary>
    public static string InShort(GlucosePanel panel)
    {
        var isCurrent = panel.Field is not (GlucoseField.Old or GlucoseField.None);
        var value = panel.Value switch
        {
            _ when panel.Field == GlucoseField.None => null,
            "LOW" => isCurrent ? "The sensor reads low" : "The sensor read low",
            "HIGH" => isCurrent ? "The sensor reads high" : "The sensor read high",
            _ => $"{panel.Value} {UnitOf(panel.Unit)}".TrimEnd(),
        };
        // What is wrong with a glucose comes before it: the number alone would be taken for the one of now.
        return isCurrent
            ? Join(panel.Name ?? "Current glucose", value, panel.State)
            : Join(panel.Name ?? (value is null ? "Glucose" : "Last glucose"), panel.State, value);
    }

    private static string? UnitOf(string? unit) => unit switch
    {
        "mmol/L" => "millimoles per liter",
        "mg/dL" => "milligrams per deciliter",
        _ => unit,
    };

    /// <summary>A voice can leave out a plus or a minus, and the change would go the other way.</summary>
    private static string ChangeOf(string detail) => Regex.Replace(
        detail, @"(^|, )([+-]?)(\d+(?:\.\d+)?)$", m => m.Groups[1].Value + (m.Groups[2].Value switch
        {
            "+" => "up " + m.Groups[3].Value,
            "-" => "down " + m.Groups[3].Value,
            _ => "no change",
        }), Options);
}
