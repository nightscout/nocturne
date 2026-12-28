using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Dexcom.Converters;

/// Dexcom Share returns Trend as either a numeric code (0-9) or a string name
/// ("Flat", "FortyFiveDown", ...). Both shapes have been observed in the wild;
/// reject neither.
internal sealed class DexcomTrendConverter : JsonConverter<GlucoseDirection>
{
    public override GlucoseDirection Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        int? number = reader.TokenType == JsonTokenType.Number
            ? reader.TryGetInt32(out var sent) ? sent : null
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var spelled) ? spelled : null;

        if (number is { } trend)
            return Enum.IsDefined((GlucoseTrend)trend) ? (GlucoseDirection)trend : GlucoseDirection.NotComputable;

        return SensorGlucoseWireFields.ParseDirection(text) ?? GlucoseDirection.NotComputable;
    }

    public override void Write(
        Utf8JsonWriter writer,
        GlucoseDirection value,
        JsonSerializerOptions options
    ) => writer.WriteStringValue(value.ToString());
}
