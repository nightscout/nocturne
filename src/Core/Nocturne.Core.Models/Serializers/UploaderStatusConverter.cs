using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Serializers;

/// <summary>
/// Reads the <c>uploader</c> of a device status. AAPS records a bare string (<c>"uploader":"GG-Host"</c>),
/// which reads as an uploader holding only its <see cref="UploaderStatus.Name"/>; it is written back
/// as that string, as Nightscout serves the document it stored. A null reads as an uploader that says nothing, and so
/// does an array, which is written back as null.
/// </summary>
/// <remarks>
/// Applied to the property, so the object branch reads <see cref="UploaderStatus"/> through its own
/// type metadata.
/// </remarks>
public class UploaderStatusConverter : JsonConverter<UploaderStatus?>
{
    public override bool HandleNull => true;

    public override UploaderStatus? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                return JsonSerializer.Deserialize<UploaderStatus>(ref reader, options);

            case JsonTokenType.Null:
                return new UploaderStatus { SentAsNull = true };

            case JsonTokenType.StartArray:
                reader.TrySkip();
                return new UploaderStatus { SentAsNull = true };

            case JsonTokenType.String:
                return new UploaderStatus { Name = reader.GetString(), SentAsName = true };

            default:
                return new UploaderStatus
                {
                    Name = JsonElement.ParseValue(ref reader).GetRawText(),
                    SentAsName = true,
                };
        }
    }

    public override void Write(Utf8JsonWriter writer, UploaderStatus? value, JsonSerializerOptions options)
    {
        if (value is null or { SentAsNull: true })
            writer.WriteNullValue();
        else if (value.SentAsName)
            writer.WriteStringValue(value.Name);
        else
            JsonSerializer.Serialize(writer, value, options);
    }
}
