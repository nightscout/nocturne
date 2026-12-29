using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Serializers;

/// <summary>
/// Writes a double JSON has no form for, an infinity or NaN, as null, as <c>JSON.stringify</c> does. The serializer
/// otherwise throws, so that one such number in a list fails the whole response.
/// </summary>
/// <remarks>
/// For responses only: a converter is not given the options' number handling, so a request read with it would refuse a
/// number sent as text.
/// </remarks>
public sealed class FiniteDoubleConverter : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDouble();

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) => WriteFinite(writer, value);

    /// <summary><paramref name="value"/> as a number, or null when it is not finite.</summary>
    public static void WriteFinite(Utf8JsonWriter writer, double value)
    {
        if (double.IsFinite(value))
            writer.WriteNumberValue(value);
        else
            writer.WriteNullValue();
    }
}
