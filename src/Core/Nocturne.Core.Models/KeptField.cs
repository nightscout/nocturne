using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

namespace Nocturne.Core.Models;

/// <summary>
/// Reads and writes a value kept under a key in a record's additional properties. A value read
/// back from the database is a <see cref="JsonElement"/>, one not yet persisted is the CLR value,
/// and each typed reader accepts both and rejects any other kind. The lenient and any-kind readers
/// instead turn a value of any kind into text, for fields an uploader may send as a string or a number.
/// </summary>
public static class KeptField
{
    /// <summary><paramref name="record"/> with <paramref name="value"/> added under <paramref name="key"/>, or unchanged when it is null.</summary>
    public static Dictionary<string, object?>? Add(Dictionary<string, object?>? record, string key, object? value)
    {
        if (value is null)
            return record;

        record ??= new();
        record[key] = value;
        return record;
    }

    public static string? String(IReadOnlyDictionary<string, object?>? record, string key) =>
        record?.GetValueOrDefault(key) switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
            _ => null,
        };

    public static double? Double(IReadOnlyDictionary<string, object?>? record, string key) =>
        record?.GetValueOrDefault(key) switch
        {
            double number => number,
            JsonElement { ValueKind: JsonValueKind.Number } number => number.GetDouble(),
            _ => null,
        };

    public static long? Long(IReadOnlyDictionary<string, object?>? record, string key) =>
        record?.GetValueOrDefault(key) switch
        {
            long number => number,
            JsonElement { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var whole) => whole,
            _ => null,
        };

    public static bool? Bool(IReadOnlyDictionary<string, object?>? record, string key) =>
        record?.GetValueOrDefault(key) switch
        {
            bool flag => flag,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            _ => null,
        };

    /// <summary>
    /// A string or JSON string as itself, null as null, and any other value as its invariant text
    /// (a JSON number as its literal, JSON <c>true</c> as <c>True</c>, JSON null as empty).
    /// </summary>
    public static string? LenientString(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
        null => null,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>A number, or text that spells a whole one, as a whole number; 0 for anything else.</summary>
    public static long LenientLong(object? value) => value switch
    {
        long l => l,
        int i => i,
        double d => (long)d,
        JsonElement { ValueKind: JsonValueKind.Number } number => number.TryGetInt64(out var n) ? n : (long)number.GetDouble(),
        JsonElement { ValueKind: JsonValueKind.String } text when long.TryParse(text.GetString(), out var parsed) => parsed,
        string s when long.TryParse(s, out var parsed) => parsed,
        _ => 0,
    };

    /// <summary>
    /// The value under <paramref name="key"/> as text whatever its kind: a string as itself, a JSON
    /// value of any other kind as its raw JSON text, any other CLR value by <c>ToString</c>.
    /// Null when absent or JSON null.
    /// </summary>
    public static string? AnyKindAsText(IReadOnlyDictionary<string, object?>? record, string key) =>
        AnyKindAsText(Value(record, key));

    /// <inheritdoc cref="AnyKindAsText(IReadOnlyDictionary{string, object?}?, string)"/>
    public static string? AnyKindAsText(object? value) => Present(value) switch
    {
        JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
        JsonElement element => element.GetRawText(),
        { } other => other.ToString(),
        null => null,
    };

    /// <summary>The value under <paramref name="key"/> as stored, or null when the record or key is absent or the value is JSON null.</summary>
    public static object? Value(IReadOnlyDictionary<string, object?>? record, string key) =>
        Present(record?.GetValueOrDefault(key));

    /// <summary>The value as stored, whatever its kind, or null when absent or JSON null.</summary>
    public static object? Present(object? value) =>
        value is null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } ? null : value;

    /// <summary>The value as a <see cref="JsonElement"/>, serialising one not yet persisted, or null when absent or JSON null.</summary>
    public static JsonElement? Json(object? value) => Present(value) switch
    {
        null => null,
        JsonElement element => element,
        var other => JsonSerializer.SerializeToElement(other),
    };

    /// <summary><paramref name="kept"/> copied into the metadata of the span or activation it is kept in.</summary>
    public static void CopyInto(IDictionary<string, object> metadata, Dictionary<string, object?>? kept)
    {
        foreach (var (key, value) in kept ?? [])
            metadata[key] = value!;
    }

    /// <summary>
    /// Span or activation metadata read as a record is, for the readers above. The same instance when it is
    /// already read-only, as a <see cref="Dictionary{TKey, TValue}"/> is.
    /// </summary>
    public static IReadOnlyDictionary<string, object?>? OfMetadata(IDictionary<string, object>? metadata) =>
        Nullable(metadata as IReadOnlyDictionary<string, object>
            ?? (metadata is null ? null : new ReadOnlyDictionary<string, object>(metadata)));

    /// <summary>
    /// <see cref="IReadOnlyDictionary{TKey, TValue}"/> is invariant in its value, so the compiler cannot see
    /// that a bag of non-null values is a bag of nullable ones.
    /// </summary>
    public static IReadOnlyDictionary<string, object?>? Nullable(IReadOnlyDictionary<string, object>? bag) =>
        (IReadOnlyDictionary<string, object?>?)(object?)bag;
}
