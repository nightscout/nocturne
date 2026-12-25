using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// The credentials in the payload of a refused treatment: its own fields, or, for one too long to keep whole, somewhere
/// in the text of its <c>excerpt</c>, which is cut and no JSON.
/// </summary>
/// <remarks>In an excerpt a field of a nested object cannot be told from one of the document, so it goes too.</remarks>
internal static partial class RefusedPayloadCredentials
{
    internal const string ExcerptKey = "excerpt";

    /// <summary><paramref name="payload"/> without them, or null when it holds none. Those that are texts are added to <paramref name="found"/>.</summary>
    public static string? Take(string payload, ISet<string>? found)
    {
        if (HoldsUploadedFieldsAttribute.Take(payload, [[]], found) is { } without)
            return without;
        if (JsonNode.Parse(payload) is not JsonObject bounded || bounded.Count != 1
            || bounded[ExcerptKey] is not JsonValue kept || !kept.TryGetValue<string>(out var excerpt))
            return null;

        var cut = Field().Replace(excerpt, field =>
        {
            if (Text(field.Groups["value"].Value) is { Length: > 0 } text)
                found?.Add(text);
            return "";
        });
        if (cut == excerpt)
            return null;

        bounded[ExcerptKey] = cut;
        return bounded.ToJsonString();
    }

    /// <summary>The text of a JSON string without its quotes, or null when the cut left an escape in two.</summary>
    private static string? Text(string escaped)
    {
        try
        {
            return JsonSerializer.Deserialize<string>($"\"{escaped}\"");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>One of <see cref="UploadedCredentials.Names"/> with a text, whose end the cut may have taken.</summary>
    [GeneratedRegex("""\"(?:secret|token)\":\"(?<value>(?:[^\"\\]|\\.)*)(?:\",?|\\?$)""", RegexOptions.CultureInvariant)]
    private static partial Regex Field();
}
