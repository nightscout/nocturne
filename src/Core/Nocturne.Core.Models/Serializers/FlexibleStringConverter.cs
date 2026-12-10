using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Serializers;

/// <summary>
/// JSON converter that handles flexible string deserialization.
/// Converts numbers, booleans, and other primitives to their string representation.
/// </summary>
/// <remarks>
/// Useful for Nightscout fields that are typed as strings but may contain numeric or boolean
/// values in some client implementations. Objects and arrays are skipped and read as <c>null</c>.
/// </remarks>
public class FlexibleStringConverter : JsonConverter<string?>
{
    public override string? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return reader.GetString();

            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var longValue))
                {
                    return longValue.ToString();
                }
                return reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture);

            case JsonTokenType.True:
                return "true";

            case JsonTokenType.False:
                return "false";

            case JsonTokenType.Null:
                return null;

            default:
                // A converter must consume exactly one value, or the whole document fails to read.
                reader.TrySkip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value);
    }
}
