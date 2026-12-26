using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Widget.Contracts;

/// <summary>
/// How a client reads the JSON of the server, which can be newer than the client. An enum name the client does not
/// know is read as unknown, so that one new value does not cost the whole answer: the enum's own <c>Unknown</c>, or,
/// where it has none, a value that is no member. It is never the first member or null, which each say something else.
/// </summary>
public static class ServerJson
{
    /// <summary>For every read of an answer of the server.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerOptions.Web)
    {
        Converters = { new TolerantEnums() },
    };

    private sealed class TolerantEnums : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(TolerantEnum<>).MakeGenericType(typeToConvert), options)!;
    }

    private sealed class TolerantEnum<TEnum>(JsonSerializerOptions options) : JsonConverter<TEnum>
        where TEnum : struct, Enum
    {
        private static readonly TEnum Unknown =
            Enum.TryParse<TEnum>("Unknown", out var own) ? own : (TEnum)Enum.ToObject(typeof(TEnum), -1);

        private readonly JsonConverter<TEnum> _names =
            (JsonConverter<TEnum>)new JsonStringEnumConverter<TEnum>().CreateConverter(typeof(TEnum), options);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            try
            {
                return _names.Read(ref reader, typeToConvert, options);
            }
            catch (JsonException) when (reader.TokenType == JsonTokenType.String)
            {
                return Unknown;
            }
        }

        public override TEnum ReadAsPropertyName(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            try
            {
                return _names.ReadAsPropertyName(ref reader, typeToConvert, options);
            }
            catch (JsonException)
            {
                return Unknown;
            }
        }

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
            _names.Write(writer, value, options);
    }
}
