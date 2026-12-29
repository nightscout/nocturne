using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Nocturne.API.Reports;

/// <summary>
/// One figure the view prints under a panel, label above value: its words, its value, its unit (printed muted, apart
/// from the value) and an optional short note under it. <see cref="ReportFacts"/> builds it.
/// <paramref name="About"/> are the fields the figure is about (<see cref="ReportAbout"/>): a chart layer prints it only
/// when it draws every one of them. Null for a figure only a table or tiles panel prints.
/// </summary>
internal sealed record ReportFact(
    string Label,
    [property: JsonIgnore] ReportText ValueText,
    string? Unit = null,
    [property: JsonIgnore] ReportText? NoteText = null,
    [property: JsonIgnore] IReadOnlyList<string>? About = null)
{
    public string Value => ValueText.Text;

    /// <inheritdoc cref="ReportText.Parts"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReportTextPart>? ValueParts => ValueText.Parts;

    public string? Note => NoteText?.Text;

    /// <inheritdoc cref="ReportText.Parts"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReportTextPart>? NoteParts => NoteText?.Parts;

    public ReportFact Of(params string[] fields) => this with { About = fields };

    /// <summary>A figure that sets the data against the profile's settings: a layer that draws both may print it, a panel's headline never does.</summary>
    [JsonIgnore]
    public bool ComparesSettings { get; init; }

    public ReportFact AgainstSettings() => this with { ComparesSettings = true };
}

/// <summary>A piece of a <see cref="ReportText"/>: its words, or a number with the fewest and the most decimals to write.</summary>
/// <param name="Text">The words; null for a number.</param>
/// <param name="Number">The number; null for words.</param>
/// <param name="MinPlaces">The fewest decimals to write.</param>
/// <param name="MaxPlaces">The most decimals to write.</param>
/// <param name="Percent">The number has its percent sign with it, where the reader's region puts it.</param>
/// <param name="Signed">A number above zero has a "+".</param>
internal sealed record ReportTextPart(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Number = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MinPlaces = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxPlaces = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Percent = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Signed = false);

/// <summary>A number inside a <see cref="ReportText"/>.</summary>
/// <param name="Value">The number, not rounded. One that is not finite prints as no value.</param>
/// <param name="Format">Its places, as zeros and number signs after the point: "0.0#" is one or two.</param>
/// <param name="Percent"><inheritdoc cref="ReportTextPart" path="/param[@name='Percent']"/></param>
/// <param name="Signed"><inheritdoc cref="ReportTextPart" path="/param[@name='Signed']"/></param>
internal readonly record struct ReportNumber(double Value, string Format = "0.#", bool Percent = false, bool Signed = false);

/// <summary>
/// A fact's value or note, written as an interpolated string whose numbers are <see cref="ReportNumber"/>s. The view
/// writes the numbers in its reader's regional format from <see cref="Parts"/>; <see cref="Text"/> is the same text in
/// the invariant culture, for a reader of the result that has no view.
/// </summary>
/// <remarks>
/// There is no conversion from a string, as it would take the text of an interpolated string and lose the numbers; words
/// alone go through <see cref="Words"/>.
/// </remarks>
[InterpolatedStringHandler]
internal sealed class ReportText
{
    private readonly List<ReportTextPart> _parts;

    public ReportText(int literalLength, int formattedCount) => _parts = new(2 * formattedCount + 1);

    /// <summary>The text of an interpolated string, where a conditional expression would otherwise make it a string.</summary>
    public static ReportText Of(ReportText text) => text;

    [return: NotNullIfNotNull(nameof(words))]
    public static ReportText? Words(string? words)
    {
        if (words is null)
            return null;
        var text = new ReportText(words.Length, 0);
        text.AppendLiteral(words);
        return text;
    }

    public void AppendLiteral(string text) => _parts.Add(new ReportTextPart(text));

    public void AppendFormatted(string? text) => AppendLiteral(text ?? string.Empty);

    public void AppendFormatted(ReportText text) => _parts.AddRange(text._parts);

    public void AppendFormatted(int count) => AppendFormatted(new ReportNumber(count, "0"));

    public void AppendFormatted(ReportNumber number)
    {
        if (!double.IsFinite(number.Value))
        {
            AppendLiteral(ReportFacts.NoValue);
            return;
        }

        var point = number.Format.IndexOf('.', StringComparison.Ordinal);
        var places = point < 0 ? string.Empty : number.Format[(point + 1)..];
        // The number the text shows, so the view and the text never round apart; adding zero turns -0 into 0.
        var shown = double.Parse(
            number.Value.ToString(number.Format, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture) + 0d;
        _parts.Add(new ReportTextPart(null, shown, places.Count(c => c == '0'), places.Length, number.Percent, number.Signed));
    }

    public string Text => string.Concat(_parts.Select(Written));

    /// <summary>The text's pieces, in order; null where it holds no number.</summary>
    public IReadOnlyList<ReportTextPart>? Parts => _parts.Exists(p => p.Number is not null) ? _parts : null;

    public override string ToString() => Text;

    private static string Written(ReportTextPart part) =>
        part.Number is not { } number ? part.Text!
        : (part.Signed && number > 0 ? "+" : string.Empty)
            + number.ToString("0." + new string('0', part.MinPlaces!.Value).PadRight(part.MaxPlaces!.Value, '#'), CultureInfo.InvariantCulture)
            + (part.Percent ? "%" : string.Empty);
}

/// <summary>
/// What a fact or a sentence is about, as a list of fields a layer must draw all of. One entry may name
/// fields that carry the same values in other units, split by '|' ("glucose|glucoseMgdl"): drawing any of
/// them draws that entry.
/// </summary>
internal static class ReportAbout
{
    public static bool DrawnBy(IReadOnlyList<string> about, IReadOnlyCollection<string> drawn) =>
        about.Count > 0 && about.All(entry => entry.Split('|').Any(drawn.Contains));
}

/// <summary>Builds a panel's <see cref="ReportFact"/>s in the display unit.</summary>
internal static class ReportFacts
{
    /// <summary>The most facts a panel carries; the summary carries the rest.</summary>
    public const int Max = 6;

    /// <summary>What stands for a figure the data does not give.</summary>
    public const string NoValue = "–";

    /// <summary>A number in a sentence or a summary, which the API writes in the invariant culture. In a fact it is a <see cref="ReportNumber"/>.</summary>
    public static string Number(double value, string format = "0.#") => value.ToString(format, CultureInfo.InvariantCulture);

    /// <summary>A fact that is one number; <see cref="NoValue"/> for none.</summary>
    public static ReportFact Figure(
        string label, double? value, string? unit = null, string format = "0.#", ReportText? note = null, bool signed = false) =>
        value is { } number
            ? new(label, $"{new ReportNumber(number, format, Signed: signed)}", unit, note)
            : new(label, ReportText.Words(NoValue), unit, note);

    public static ReportFact Percent(string label, double? value, ReportText? note = null) => Figure(label, value, "%", note: note);

    public static ReportFact Glucose(string label, double mgdl, bool useMmol, ReportText? note = null) =>
        Figure(label, ReportGlucose.Scale(mgdl, useMmol), GlucoseUnit(useMmol), GlucoseFormat(useMmol), note);

    public static ReportFact Count(string label, long count, string? unit = null, ReportText? note = null) =>
        Figure(label, count, unit, "0", note);

    /// <summary>A mg/dL value inside a fact's text, in the display unit.</summary>
    public static ReportNumber GlucoseNumber(double mgdl, bool useMmol, bool signed = false) =>
        new(ReportGlucose.Scale(mgdl, useMmol), GlucoseFormat(useMmol), Signed: signed);

    /// <summary>The places of a value in the display unit: one for mmol/L, none for mg/dL.</summary>
    public static string GlucoseFormat(bool useMmol) => useMmol ? "0.0" : "0";

    public static string GlucoseUnit(bool useMmol) => useMmol ? "mmol/L" : "mg/dL";

    /// <summary>
    /// "2026-10-15 19:39 to 2026-10-29 19:39 Australia/Sydney" in the tenant's zone, the zone the
    /// charts' time axes are drawn in, written as <paramref name="clock"/> writes dates and times;
    /// "... UTC" when the tenant has none.
    /// </summary>
    public static string Window(DateTimeOffset from, DateTimeOffset to, ReportClock? clock = null)
    {
        clock ??= ReportClock.Utc;
        return $"{clock.DateTime(from)} to {clock.DateTime(to)} {clock.ZoneName}";
    }

    /// <summary>"2026-10-26 14:05 Australia/Sydney": one instant in the tenant's zone, "... UTC" when it has none.</summary>
    public static string Instant(DateTimeOffset at, ReportClock? clock = null)
    {
        clock ??= ReportClock.Utc;
        return $"{clock.DateTime(at)} {clock.ZoneName}";
    }

    /// <summary>"7 readings in 13.5 days", in a note.</summary>
    public static ReportText InDays(int count, string noun, double days) => $"{Counted(count, noun)} in {new ReportNumber(days)} days";

    /// <summary><see cref="Plural"/>, in a note.</summary>
    public static ReportText Counted(int count, string noun) => $"{count} {(count == 1 ? noun : noun + "s")}";

    /// <summary>"1 reading" or "4025 readings".</summary>
    public static string Plural(int count, string noun) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? noun : noun + "s")}");
}

/// <summary>
/// How a report writes the dates and times in its sentences, facts and subtitles: in the tenant's zone, in the order
/// the reader's region writes a date (with English month names, as the sentences are English) and with the reader's
/// clock. A reader with no region gets ISO dates, and one with no clock a 24-hour clock. <paramref name="Region"/> is a
/// region format tag, as the display preferences hold it (<c>en-US</c>, <c>de-DE</c>).
/// </summary>
internal sealed record ReportClock(TimeZoneInfo? Zone = null, bool? Hour12 = null, string? Region = null)
{
    public static readonly ReportClock Utc = new();

    /// <summary>Each region's order, worked out once: a report writes hundreds of dates, and an unknown region throws.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, char?> Orders = new(StringComparer.Ordinal);

    /// <summary>The zone's IANA name, or UTC.</summary>
    public string ZoneName => Zone is null ? "UTC"
        : TimeZoneInfo.TryConvertWindowsIdToIanaId(Zone.Id, out var iana) ? iana : Zone.Id;

    private string DatePattern => Order(Region) switch
    {
        'd' => "d MMM yyyy",
        'M' => "MMM d, yyyy",
        _ => "yyyy-MM-dd",
    };

    private string TimePattern => Hour12 == true ? "h:mm tt" : "HH:mm";

    /// <summary>"2 Nov 2026", "Nov 2, 2026" or "2026-11-02".</summary>
    public string Date(DateOnly day) => day.ToString(DatePattern, CultureInfo.InvariantCulture);

    /// <summary>The local date of <paramref name="at"/> in the zone, written as <see cref="Date(DateOnly)"/> writes it.</summary>
    public string Date(DateTimeOffset at) =>
        Date(DateOnly.FromDateTime(Zone is null ? at.UtcDateTime : TimeZoneInfo.ConvertTime(at, Zone).DateTime));

    /// <summary>The date and time of <paramref name="at"/> in the zone: "2 Nov 2026 11:48", "Nov 2, 2026 11:48 AM".</summary>
    public string DateTime(DateTimeOffset at)
    {
        var local = Zone is null ? at.UtcDateTime : TimeZoneInfo.ConvertTime(at, Zone).DateTime;
        return $"{Date(DateOnly.FromDateTime(local))} {local.ToString(TimePattern, CultureInfo.InvariantCulture)}";
    }

    /// <summary>Which of day, month or year the region writes first; null for no region, or one .NET does not know.</summary>
    private static char? Order(string? region) =>
        string.IsNullOrWhiteSpace(region) ? null : Orders.GetOrAdd(region, ReadOrder);

    private static char? ReadOrder(string region)
    {
        try
        {
            var pattern = CultureInfo.GetCultureInfo(region, predefinedOnly: true).DateTimeFormat.ShortDatePattern;
            return pattern.FirstOrDefault(c => c is 'd' or 'M' or 'y') is var first and not '\0' ? first : null;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }
}
