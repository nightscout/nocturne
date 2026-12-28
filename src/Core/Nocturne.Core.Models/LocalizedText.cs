using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.Core.Models;

/// <summary>
/// Text a sender gives as one string, or as an object with a text for each language code
/// (<c>{ "en": "...", "de": "..." }</c>), kept in the order it was sent.
/// </summary>
[JsonConverter(typeof(LocalizedTextConverter))]
public sealed class LocalizedText
{
    private LocalizedText(string? plain, IReadOnlyList<KeyValuePair<string, string>> byLanguage)
    {
        Plain = plain;
        ByLanguage = byLanguage;
    }

    /// <summary>The one text for every reader, or null when it was sent by language.</summary>
    public string? Plain { get; }

    /// <summary>The texts by language code as sent, repeated codes included; empty for a plain string.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> ByLanguage { get; }

    /// <summary>Every text a reader can get.</summary>
    public IEnumerable<string> Texts => Plain is { } plain ? [plain] : ByLanguage.Select(entry => entry.Value);

    public static LocalizedText Of(IEnumerable<KeyValuePair<string, string>> byLanguage) => new(null, [.. byLanguage]);

    public static implicit operator LocalizedText(string text) => new(text, []);

    /// <summary>
    /// The text for a reader of <paramref name="language"/>: that language's, else the English one, else
    /// the first. Codes compare without case.
    /// </summary>
    public string For(string? language) => Plain ?? In(language) ?? In(UserDisplayPreferences.DefaultLanguage) ?? ByLanguage[0].Value;

    private string? In(string? language) =>
        ByLanguage.FirstOrDefault(entry => string.Equals(entry.Key, language, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>Reads and writes a <see cref="LocalizedText"/> as the string or the object it was sent as.</summary>
public sealed class LocalizedTextConverter : JsonConverter<LocalizedText>
{
    public override LocalizedText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString()!;
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("The text must be a string, or an object with a text for each language code.");

        var entries = new List<KeyValuePair<string, string>>();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var language = reader.GetString()!;
            reader.Read();
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException("The text of a language must be a string.");
            entries.Add(new(language, reader.GetString()!));
        }

        return LocalizedText.Of(entries);
    }

    public override void Write(Utf8JsonWriter writer, LocalizedText value, JsonSerializerOptions options)
    {
        if (value.Plain is { } plain)
        {
            writer.WriteStringValue(plain);
            return;
        }

        writer.WriteStartObject();
        foreach (var (language, text) in value.ByLanguage)
            writer.WriteString(language, text);
        writer.WriteEndObject();
    }
}
