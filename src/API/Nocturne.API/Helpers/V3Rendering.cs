using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Nocturne.API.Helpers;

/// <summary>
/// The output formats of a v3 read, as Nightscout 15.0.9 offers and writes them
/// (<c>lib/api3/shared/renderer.js</c>): JSON, CSV and XML, by the request's <c>Accept</c>.
/// </summary>
internal static partial class V3Rendering
{
    internal const string Json = "application/json";
    internal const string Csv = "text/csv";
    internal const string Xml = "application/xml";

    /// <summary>In the order one is taken when the request likes several alike.</summary>
    private static readonly string[] Offered = [Json, Csv, Xml];

    /// <summary>The format the <c>Accept</c> header asks for, or null when it takes none of them.</summary>
    internal static string? Negotiate(IList<string>? accept)
    {
        if (accept is null or [] || !MediaTypeHeaderValue.TryParseList(accept, out var ranges) || ranges.Count == 0)
            return Json;

        return Offered
            .Select((type, order) => (Type: type, Order: order, Match: MostSpecific(new MediaTypeHeaderValue(type), ranges)))
            .Where(offer => offer.Match is { Quality: not 0 })
            .OrderByDescending(offer => offer.Match!.Quality ?? 1)
            .ThenByDescending(offer => Specificity(offer.Match!))
            .ThenBy(offer => ranges.IndexOf(offer.Match!))
            .ThenBy(offer => offer.Order)
            .Select(offer => offer.Type)
            .FirstOrDefault();
    }

    private static MediaTypeHeaderValue? MostSpecific(MediaTypeHeaderValue type, IList<MediaTypeHeaderValue> ranges) =>
        ranges.Where(type.IsSubsetOf).MaxBy(Specificity);

    private static int Specificity(MediaTypeHeaderValue range) => range.MatchesAllTypes ? 0 : range.MatchesAllSubTypes ? 1 : 2;

    /// <summary>
    /// The documents as CSV with a header line. The first document names the columns. An object or an array is written
    /// as JSON, true as 1, and false as nothing.
    /// </summary>
    internal static string ToCsv(IReadOnlyList<JsonObject> documents)
    {
        if (documents.Count == 0)
            return "";

        var columns = documents[0].Select(field => field.Key).ToList();
        var csv = new StringBuilder();
        AppendLine(columns);
        foreach (var document in documents)
            AppendLine(columns.Select(column => CellOf(document[column])));
        return csv.ToString();

        void AppendLine(IEnumerable<string> cells) => csv.AppendJoin(',', cells.Select(Quoted)).Append('\n');
    }

    private static string CellOf(JsonNode? value) => value?.GetValueKind() switch
    {
        null or JsonValueKind.Null or JsonValueKind.False => "",
        JsonValueKind.True => "1",
        JsonValueKind.String => value.GetValue<string>(),
        _ => value.ToJsonString(NotEscaped),
    };

    private static readonly JsonSerializerOptions NotEscaped =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Quoted(string cell) =>
        cell.AsSpan().IndexOfAny(",\"\n\r") < 0 ? cell : $"\"{cell.Replace("\"", "\"\"")}\"";

    /// <summary>
    /// A document as an <c>item</c> element, or an array of them in <c>items</c>. An array under a name holds an
    /// element of that name in the singular for each of its values.
    /// </summary>
    internal static string ToXml(JsonNode documents)
    {
        using var stream = new MemoryStream();
        using (var xml = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.None,
        }))
        {
            WriteElement(xml, documents is JsonArray ? ArrayRoot : Singular(ArrayRoot), documents);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private const string ArrayRoot = "items";

    private static void WriteElement(XmlWriter xml, string name, JsonNode? value)
    {
        xml.WriteStartElement(name);
        switch (value)
        {
            case JsonObject document:
                foreach (var (field, child) in document)
                    WriteElement(xml, SafeName(field), child);
                break;
            case JsonArray array:
                // Nightscout names a value of an array that is itself in an array "item"
                foreach (var item in array)
                    WriteElement(xml, name == Singular(name) ? Singular(ArrayRoot) : Singular(name), item);
                break;
            case not null when value.GetValueKind() == JsonValueKind.String:
                if (NotXml().Replace(value.GetValue<string>(), "") is { Length: > 0 } text)
                    xml.WriteString(text);
                break;
            case not null:
                xml.WriteString(value.ToJsonString());
                break;
        }

        xml.WriteEndElement();
    }

    private static string SafeName(string field) =>
        ElementName().IsMatch(field) ? field : "_encoded_" + WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(field));

    private static string Singular(string name) =>
        name.EndsWith("ies", StringComparison.Ordinal) ? name[..^3] + "y"
        : name.Length > 1 && name.EndsWith('s') ? name[..^1]
        : name;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9._-]*$")]
    private static partial Regex ElementName();

    /// <summary>Characters XML 1.0 has no form for, half of a surrogate pair included.</summary>
    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\uFFFE\uFFFF]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]")]
    private static partial Regex NotXml();
}
