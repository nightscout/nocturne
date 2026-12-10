using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Serializers;

/// <summary>
/// JSON converter for a string key whose value, when it is not a JSON string, reads as missing.
/// </summary>
/// <remarks>
/// Unlike <see cref="FlexibleStringConverter"/> it does not turn a number or bool into its text, for a
/// key where that text would be a value the client never meant. A number, bool, object or array is
/// consumed whole, so the rest of the document still reads, and gives <c>null</c>.
/// </remarks>
public class StringOrMissingConverter : JsonConverter<string?>
{
    public override string? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            // Skip throws when the reader holds a partial buffer, as a request body is read in.
            reader.TrySkip();
        }

        return null;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value);
    }
}
