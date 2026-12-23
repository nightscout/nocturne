using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Serializers;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Configuration;

/// <summary>
/// Reads the documents of a v1 write as Nightscout stores them: a value its field cannot hold is left out, and the
/// rest of the document and of the batch is kept. An uploader sends a refused batch again and again, so a refusal
/// for one value would hold back every later record.
/// </summary>
/// <remarks>
/// <para>
/// A number in a time field that is text is read as Unix milliseconds whatever its size, as v1 of Nightscout does.
/// v3 reads a small one as seconds (<see cref="Helpers.V3UploadTime"/>), so it must not read a document with these options.
/// </para>
/// <para>
/// A <see cref="Profile"/> is refused for a value that cannot be read: a therapy setting left out unseen would
/// change what is dosed from it. Only its times are read as above.
/// </para>
/// </remarks>
public static class NightscoutUploadBody
{
    private static readonly HashSet<Type> LenientDocuments =
        [typeof(Treatment), typeof(Entry), typeof(DeviceStatus), typeof(Activity), typeof(Food)];

    internal static JsonOptions Lenient { get; } = Create(LeaveOutUnreadable);

    internal static JsonOptions ProfileTimes { get; } = Create(ReadProfileTimes);

    /// <summary>The options a v1 write of a <paramref name="document"/> is read with, or null for a type that is no uploaded document.</summary>
    internal static JsonOptions? OptionsFor(Type document) =>
        LenientDocuments.Contains(document) ? Lenient
        : document == typeof(Profile) ? ProfileTimes
        : null;

    /// <inheritdoc cref="NightscoutJsonBody.ReadObject{T}(JsonElement)"/>
    public static T? ReadObject<T>(JsonElement body) where T : class => Read<T>(Storable(body));

    /// <summary>The documents in an object or an array body, or null for any other body. Null elements are skipped.</summary>
    /// <exception cref="JsonException">An element is no document, or a profile holds a value that cannot be read.</exception>
    public static List<T>? ReadObjects<T>(JsonElement body) where T : class => ReadObjects(body, Read<T>);

    /// <summary><see cref="ReadObjects{T}(JsonElement)"/> with each document identified as <see cref="NightscoutJsonBody.Identified{T}"/> does.</summary>
    public static List<T>? ReadObjects<T>(JsonElement body, Action<T, string> identify) where T : class =>
        ReadObjects(body, document => NightscoutJsonBody.Identified(document, Read<T>(document), identify));

    /// <summary><see cref="ReadObject{T}(JsonElement)"/> identified as <see cref="NightscoutJsonBody.Identified{T}"/> does.</summary>
    public static T? ReadObject<T>(JsonElement body, Action<T, string> identify) where T : class
    {
        var document = Storable(body);
        return NightscoutJsonBody.Identified(document, Read<T>(document), identify);
    }

    private static List<T>? ReadObjects<T>(JsonElement body, Func<JsonElement, T?> read) where T : class =>
        NightscoutJsonBody.ReadObjects(Storable(body), read);

    private static T? Read<T>(JsonElement document) where T : class =>
        document.Deserialize<T>((OptionsFor(typeof(T)) ?? throw new NotSupportedException(typeof(T).Name)).JsonSerializerOptions);

    /// <summary>
    /// <paramref name="body"/> with each escape of an unpaired surrogate repaired
    /// (<see cref="StorableText.RepairJsonEscapes"/>), which would otherwise lose the whole text that holds it.
    /// </summary>
    private static JsonElement Storable(JsonElement body)
    {
        if (body.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return body;

        var json = body.GetRawText();
        if (!json.Contains(@"\ud", StringComparison.OrdinalIgnoreCase))
            return body;

        using var repaired = JsonDocument.Parse(StorableText.RepairJsonEscapes(json));
        return repaired.RootElement.Clone();
    }

    private static JsonOptions Create(Action<JsonTypeInfo> modifier)
    {
        var options = NightscoutJsonBody.Create();
        options.JsonSerializerOptions.TypeInfoResolver =
            options.JsonSerializerOptions.TypeInfoResolver!.WithAddedModifier(modifier);
        return options;
    }

    private static void ReadProfileTimes(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Type != typeof(Profile))
            return;

        foreach (var property in typeInfo.Properties.Where(p => p.Name is "startDate" or "created_at"))
            property.CustomConverter = new MillisecondsOrTextConverter();
    }

    private static void LeaveOutUnreadable(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
            return;

        foreach (var property in typeInfo.Properties.Where(p => p is { Set: not null, IsExtensionData: false }))
        {
            property.CustomConverter = (JsonConverter)Activator.CreateInstance(
                typeof(UnreadableAsDefaultConverter<>).MakeGenericType(property.PropertyType),
                ReaderOf(typeInfo.Type, property),
                () => property.Get?.Invoke(typeInfo.CreateObject!()))!;
        }
    }

    /// <summary>The converter that reads the most forms of the property, or null for the one its type has.</summary>
    private static JsonConverter? ReaderOf(Type document, JsonPropertyInfo property)
    {
        if (property.PropertyType == typeof(string) && property.Name is "created_at" or "eventTime")
            return new MillisecondsOrTextConverter();
        if (document == typeof(Activity) && property.Name == "timestamp")
            return new MillisecondsFromTextConverter();
        if (property.CustomConverter is { } own)
            return own;

        // NIGHTSCOUT-COMPAT: only the boolean false deletes a document. Its text is no delete.
        if (property.Name == "isValid")
            return null;

        return property.PropertyType switch
        {
            var type when type == typeof(string) => new FlexibleStringConverter(),
            var type when type == typeof(double?) => new FlexibleNullableDoubleConverter(),
            var type when type == typeof(int?) => new FlexibleNullableIntConverter(),
            var type when type == typeof(long?) => new FlexibleNullableLongConverter(),
            var type when type == typeof(long) => new FlexibleLongConverter(),
            var type when type == typeof(bool?) => new FlexibleBooleanJsonConverter(),
            var type when type == typeof(bool) => new FlexibleNonNullableBooleanJsonConverter(),
            _ => null,
        };
    }

    /// <summary>
    /// Reads a property with <paramref name="inner"/>, or as its type is read when that is null, and as
    /// <paramref name="unset"/>, the value of a document that does not name it, when it cannot be read.
    /// </summary>
    private sealed class UnreadableAsDefaultConverter<T>(JsonConverter? inner, Func<object?> unset) : JsonConverter<T>
    {
        private readonly JsonConverter<T>? _inner = (JsonConverter<T>?)inner;

        public override bool HandleNull => true;

        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // The property is consumed whole first, so a read that fails half way leaves the document readable.
            var value = reader;
            reader.TrySkip();
            try
            {
                return ReadValue(ref value, typeToConvert, options) ?? Unset();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                return Unset();
            }
        }

        private T? ReadValue(ref Utf8JsonReader value, Type typeToConvert, JsonSerializerOptions options)
        {
            if (_inner is null)
                return JsonSerializer.Deserialize<T>(ref value, options);

            return value.TokenType == JsonTokenType.Null && default(T) is null && !_inner.HandleNull
                ? default
                : _inner.Read(ref value, typeToConvert, options);
        }

        /// <summary>None for a nullable value, whose property may compute one from other fields when it is read.</summary>
        private T? Unset() => typeof(T).IsValueType && default(T) is null ? default : (T?)unset();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            throw new NotSupportedException("These options read uploads only.");
    }

    /// <summary>Reads a number of Unix milliseconds in a time field that is text as its ISO 8601 form, and zero as no time.</summary>
    private sealed class MillisecondsOrTextConverter : FlexibleStringConverter
    {
        private static readonly double Earliest = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
        private static readonly double Latest = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out var mills)
                || mills < Earliest || mills > Latest)
                return base.Read(ref reader, typeToConvert, options);

            return mills == 0 ? null : IsoTimestamp.FromUnixMilliseconds((long)mills);
        }
    }

    /// <summary>Reads the text of a time in a field that holds Unix milliseconds.</summary>
    private sealed class MillisecondsFromTextConverter : FlexibleNullableLongConverter
    {
        public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            base.Read(ref reader, typeToConvert, options)
            ?? (reader.TokenType == JsonTokenType.String && UploaderTimestamp.TryParse(reader.GetString(), out var time)
                ? time.ToUnixTimeMilliseconds()
                : null);
    }
}
