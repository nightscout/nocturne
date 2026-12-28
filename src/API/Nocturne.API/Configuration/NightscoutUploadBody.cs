using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Constants;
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
/// A dose that cannot be read is marked on its treatment (<see cref="UnreadDoses"/>), so it takes nothing from a
/// stored one. A <see cref="Profile"/> and a <see cref="Food"/> are refused for a number that cannot be read: a therapy
/// setting or the carbs of a food left out unseen would change what is dosed from them.
/// </para>
/// </remarks>
public static class NightscoutUploadBody
{
    private static readonly HashSet<Type> LenientDocuments =
        [typeof(Treatment), typeof(Entry), typeof(DeviceStatus), typeof(Activity)];

    internal static JsonOptions Lenient { get; } = Create(info => ReadEveryForm(info, leaveOutUnreadable: true));

    internal static JsonOptions Foods { get; } = Create(info => ReadEveryForm(info, leaveOutUnreadable: false));

    internal static JsonOptions ProfileTimes { get; } = Create(ReadProfileTimes);

    /// <summary>The options a v1 write of a <paramref name="document"/> is read with, or null for a type that is no uploaded document.</summary>
    internal static JsonOptions? OptionsFor(Type document) =>
        LenientDocuments.Contains(document) ? Lenient
        : document == typeof(Food) ? Foods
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

    /// <summary><see cref="ReadObject{T}(JsonElement)"/> for a <paramref name="type"/> <see cref="OptionsFor"/> knows.</summary>
    internal static object? ReadObject(JsonElement body, Type type) => Read(Storable(body), type);

    private static T? Read<T>(JsonElement document) where T : class => (T?)Read(document, typeof(T));

    private static object? Read(JsonElement document, Type type)
    {
        var options = OptionsFor(type) ?? throw new NotSupportedException(type.Name);
        var read = document.Deserialize(type, options.JsonSerializerOptions);
        if (read is Treatment treatment)
        {
            MarkUnreadDoses(document, treatment);
            UnreadDoseFields.KeepSent(treatment, document);
        }
        if (read is Treatment { Mills: 0 } or Entry { Mills: 0 } || (read is Activity { Mills: 0 } activity && ActivityTime.IsUndated(activity)))
            ((ProcessableDocumentBase)read).Mills = OutOfRangeTime(document);
        return read;
    }

    private static readonly string[] TextTimes = ["created_at", "eventTime", "dateString"];

    /// <summary>
    /// The number a text field of time holds when no date can hold it, or 0. As text it would read as no time, which
    /// dates the record now, where the write must refuse it (<see cref="RepresentableInstant"/>). A device status is left out: its sections can hold
    /// the time it is dated by.
    /// </summary>
    private static long OutOfRangeTime(JsonElement document) =>
        TextTimes.Select(field => document.TryGetProperty(field, out var sent) ? RepresentableInstant.OutOfRange(sent) : null)
            .FirstOrDefault(mills => mills is not null) ?? 0;

    /// <summary>
    /// Marks the doses of a treatment that cannot be read. A temp basal is marked on its rate alone
    /// (<see cref="Treatment.RateIsUnread"/>), as its duration marks itself: <see cref="UnreadDoses.Rate"/> would keep the
    /// stored one whole, and lose the field beside it that can be read.
    /// </summary>
    private static void MarkUnreadDoses(JsonElement document, Treatment treatment)
    {
        if (UnreadDoseFields.LacksSentRate(document, treatment))
            treatment.Rate = double.NaN;

        var unread = UnreadDoseFields.Of(document, treatment);
        treatment.UnreadDoses = TreatmentTypes.IsTempBasal(treatment.EventType) ? unread & UnreadDoses.Carbs : unread;
    }

    /// <summary>
    /// <paramref name="body"/> with each escape of an unpaired surrogate or a NUL repaired
    /// (<see cref="StorableText.RepairJsonEscapes"/>): the one would lose the whole text that holds it, and the other
    /// cannot be sent to the database, not even to look for a stored record.
    /// </summary>
    private static JsonElement Storable(JsonElement body)
    {
        if (body.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return body;

        var json = body.GetRawText();
        if (!json.Contains(@"\ud", StringComparison.OrdinalIgnoreCase) && !json.Contains(@"\u0000", StringComparison.Ordinal))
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

    private static void ReadEveryForm(JsonTypeInfo typeInfo, bool leaveOutUnreadable)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
            return;

        foreach (var property in typeInfo.Properties.Where(p => p is { Set: not null, IsExtensionData: false }))
        {
            property.CustomConverter = (JsonConverter)Activator.CreateInstance(
                typeof(EveryFormConverter<>).MakeGenericType(property.PropertyType),
                ReaderOf(typeInfo.Type, property),
                () => FoodAmounts.IsAmount(typeInfo.Type, property.Name) ? double.NaN : property.Get?.Invoke(typeInfo.CreateObject!()),
                leaveOutUnreadable)!;
        }
    }

    /// <summary>The converter that reads the most forms of the property, or null for the one its type has.</summary>
    private static JsonConverter? ReaderOf(Type document, JsonPropertyInfo property)
    {
        if (property.PropertyType == typeof(string) && property.Name is "created_at" or "eventTime" or "dateString")
            return new MillisecondsOrTextConverter();
        // NIGHTSCOUT-COMPAT: Nightscout reads neither field of a treatment and dates it now. A dose sent with its time
        // in one keeps that time, or it would count in insulin on board again.
        if (property.Name is "date" or "mills" || (document == typeof(Activity) && property.Name == "timestamp"))
            return property.PropertyType == typeof(long) ? new RequiredMillisecondsConverter() : new MillisecondsFromTextConverter();
        if (property.CustomConverter is { } own)
            return own;

        // NIGHTSCOUT-COMPAT: only the boolean false deletes a document. Its text is no delete.
        if (property.Name == "isValid")
            return new LiteralBooleanConverter();

        return property.PropertyType switch
        {
            var type when type == typeof(string) => new FlexibleStringConverter(),
            var type when type == typeof(double?) => new FlexibleNullableDoubleConverter(),
            var type when type == typeof(int?) => new FlexibleNullableIntConverter(),
            var type when type == typeof(int) => new RequiredConverter<int>(new FlexibleNullableIntConverter()),
            var type when type == typeof(double) => new RequiredConverter<double>(new FlexibleNullableDoubleConverter()),
            var type when type == typeof(long?) => new FlexibleNullableLongConverter(),
            var type when type == typeof(long) => new FlexibleLongConverter(),
            var type when type == typeof(bool?) => new FlexibleBooleanJsonConverter(),
            var type when type == typeof(bool) => new FlexibleNonNullableBooleanJsonConverter(),
            _ => null,
        };
    }

    /// <summary>
    /// Reads a property with <paramref name="inner"/>, or as its type is read when that is null, and as
    /// <paramref name="unset"/>, the value of a document that does not name it, when it is null or blank. One that cannot
    /// be read is unset too when <paramref name="leaveOutUnreadable"/>, and else refuses the document.
    /// </summary>
    private sealed class EveryFormConverter<T>(JsonConverter? inner, Func<object?> unset, bool leaveOutUnreadable) : JsonConverter<T>
    {
        private readonly JsonConverter<T>? _inner = (JsonConverter<T>?)inner;

        public override bool HandleNull => true;

        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // The property is consumed whole first, so a read that fails half way leaves the document readable.
            var value = reader;
            reader.TrySkip();
            if (typeof(T).IsValueType && IsBlank(ref value))
                return Unset();

            try
            {
                return ReadValue(ref value, typeToConvert, options) ?? Unset();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                return leaveOutUnreadable ? Unset() : throw new JsonException("The value cannot be read.", ex);
            }
        }

        private static bool IsBlank(ref Utf8JsonReader value) =>
            value.TokenType == JsonTokenType.Null
            || (value.TokenType == JsonTokenType.String && !value.ValueSpan.ContainsAnyExcept(" "u8));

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
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out var mills)
                || mills < RepresentableInstant.EarliestMills || mills > RepresentableInstant.LatestMills)
                return base.Read(ref reader, typeToConvert, options);

            return mills == 0 ? null : IsoTimestamp.FromUnixMilliseconds((long)mills);
        }
    }

    /// <summary>Reads <c>true</c> and <c>false</c>, and any other value as none.</summary>
    private sealed class LiteralBooleanConverter : JsonConverter<bool?>
    {
        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType is JsonTokenType.True or JsonTokenType.False ? reader.GetBoolean() : null;

        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options) =>
            throw new NotSupportedException("These options read uploads only.");
    }

    /// <summary>Reads the forms <paramref name="flexible"/> does, and refuses what it reads as none.</summary>
    private sealed class RequiredConverter<T>(JsonConverter<T?> flexible) : JsonConverter<T> where T : struct
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            flexible.Read(ref reader, typeof(T?), options) ?? throw new JsonException();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            throw new NotSupportedException("These options read uploads only.");
    }

    /// <summary><see cref="MillisecondsFromTextConverter"/> for a field that holds zero when it has no time.</summary>
    private sealed class RequiredMillisecondsConverter : JsonConverter<long>
    {
        private static readonly MillisecondsFromTextConverter Times = new();

        public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Times.Read(ref reader, typeof(long?), options) ?? 0;

        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
            throw new NotSupportedException("These options read uploads only.");
    }

    /// <summary>Reads the text of a time in a field that holds Unix milliseconds.</summary>
    private sealed class MillisecondsFromTextConverter : FlexibleNullableMillsConverter
    {
        public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            base.Read(ref reader, typeToConvert, options)
            ?? (reader.TokenType == JsonTokenType.String && UploaderTimestamp.TryParse(reader.GetString(), out var time)
                ? time.ToUnixTimeMilliseconds()
                : null);
    }
}
