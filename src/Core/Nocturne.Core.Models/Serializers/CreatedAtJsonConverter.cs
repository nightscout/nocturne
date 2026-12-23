using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Serializers;

/// <summary>
/// Reads an uploaded <c>created_at</c> sent as Unix milliseconds as the ISO 8601 instant it names, as
/// Nightscout stores it. A string is kept as sent.
/// </summary>
/// <remarks>
/// Read as a string alone, one numeric <c>created_at</c> fails the whole batch with a 400, and an
/// uploader sends a refused batch again forever. A number outside the calendar reads as null, which is
/// no time given.
/// </remarks>
public sealed class CreatedAtJsonConverter : JsonConverter<string?>
{
    private static readonly double MinMillis = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly double MaxMillis = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.Number)
            return reader.GetString();

        return reader.TryGetDouble(out var millis) && millis >= MinMillis && millis <= MaxMillis
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)millis).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
