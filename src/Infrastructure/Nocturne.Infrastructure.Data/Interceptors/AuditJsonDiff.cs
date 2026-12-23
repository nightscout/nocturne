using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Interceptors;

/// <summary>
/// The audit form of an <see cref="AuditJsonDiffAttribute"/> column: one entry per value, keyed by the
/// column's property name and the value's path, an object key as <c>/key</c> (with <c>~</c>, <c>/</c> and
/// <c>[</c> escaped as <c>~0</c>, <c>~1</c> and <c>~2</c>) and an array item as <c>[index]</c>.
/// </summary>
/// <remarks>
/// <para>
/// A value is recorded as its JSON text (<c>true</c>, <c>"time"</c>, <c>null</c>), and a value that is
/// absent as no text at all. What is not the value is recorded as text that is not JSON, so it cannot be
/// read as one: a value longer than <see cref="MaxValueLength"/> as its length and the start of its
/// SHA-256 (<c>[305 characters, sha256 1a2b3c4d]</c>), a value under a redacted key as <c>[redacted]</c>.
/// </para>
/// <para>
/// A document of the column contributes at most <see cref="MaxEntries"/> entries and
/// <see cref="MaxBytes"/> bytes to a row. Past either, the row records how many values changed
/// (<c>[n values changed]</c>), or in a snapshot how many it holds (<c>[n values]</c>), under the
/// property name alone. A document of more than <see cref="MaxValues"/> values is not read past that
/// many: the row records its length (<c>[a document of n characters changed]</c>,
/// <c>[a document of n characters]</c>). A value that is not JSON is recorded under the property name as
/// the JSON string it is.
/// </para>
/// </remarks>
internal static class AuditJsonDiff
{
    internal const int MaxEntries = 200;

    internal const int MaxBytes = 16 * 1024;

    internal const int MaxValueLength = 256;

    internal const int MaxValues = 5_000;

    private const string RedactedValue = "[redacted]";

    private static readonly JsonSerializerOptions ValueText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static void AddChanges(
        IDictionary<string, object> changes,
        string property,
        AuditJsonDiffAttribute options,
        string? oldJson,
        string? newJson)
    {
        if (Values(property, oldJson, options) is not { } before || Values(property, newJson, options) is not { } after)
        {
            changes[property] = $"[a document of {Math.Max(oldJson?.Length ?? 0, newJson?.Length ?? 0)} characters changed]";
            return;
        }

        var changed = 0;
        foreach (var path in Paths(before, after))
        {
            if (before.GetValueOrDefault(path) != after.GetValueOrDefault(path))
                changed++;
        }

        if (changed == 0)
            return;

        var entries = changed > MaxEntries
            ? null
            : Paths(before, after)
                .Where(path => before.GetValueOrDefault(path) != after.GetValueOrDefault(path))
                .ToDictionary(
                    path => path,
                    path => (object?)new Dictionary<string, string?>
                    {
                        ["old"] = before.GetValueOrDefault(path)?.Recorded(),
                        ["new"] = after.GetValueOrDefault(path)?.Recorded()
                    });

        if (entries is not null && Fits(entries))
        {
            foreach (var (path, entry) in entries)
                changes[path] = entry!;
        }
        else
        {
            changes[property] = $"[{changed} values changed]";
        }
    }

    internal static void AddSnapshot(
        IDictionary<string, object?> snapshot, string property, AuditJsonDiffAttribute options, string? json)
    {
        if (Values(property, json, options) is not { } values)
        {
            snapshot[property] = $"[a document of {json!.Length} characters]";
            return;
        }

        var entries = values.Count > MaxEntries
            ? null
            : values.ToDictionary(v => v.Key, v => (object?)v.Value.Recorded());

        if (entries is not null && Fits(entries))
        {
            foreach (var (path, value) in entries)
                snapshot[path] = value;
        }
        else
        {
            snapshot[property] = $"[{values.Count} values]";
        }
    }

    private static IEnumerable<string> Paths(Dictionary<string, Value> before, Dictionary<string, Value> after) =>
        before.Keys.Concat(after.Keys.Where(path => !before.ContainsKey(path)));

    private static bool Fits(Dictionary<string, object?> entries) =>
        JsonSerializer.SerializeToUtf8Bytes(entries, MutationAuditInterceptor.JsonOptions).Length <= MaxBytes;

    /// <param name="Kind">The JSON kind of the value, compared with its text to tell a change.</param>
    /// <param name="Text">The value's JSON text, or a string's own text, compared to tell a change.</param>
    /// <param name="Redacted">Whether the audit row records <see cref="RedactedValue"/> in its place.</param>
    private sealed record Value(JsonValueKind Kind, string Text, bool Redacted)
    {
        public string Recorded() =>
            Redacted ? RedactedValue
            : Text.Length > MaxValueLength
                ? $"[{Text.Length} characters, sha256 {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text)))[..8]}]"
            : Kind == JsonValueKind.String ? JsonSerializer.Serialize(Text, ValueText)
            : Text;
    }

    /// <summary>The document's values by path, or null when it holds more than <see cref="MaxValues"/>.</summary>
    private static Dictionary<string, Value>? Values(string property, string? json, AuditJsonDiffAttribute options)
    {
        var values = new Dictionary<string, Value>(StringComparer.Ordinal);
        if (json is null)
            return values;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            values[property] = new Value(JsonValueKind.String, json, Redacted: false);
            return values;
        }

        using (document)
            return Collect(document.RootElement, property, options, values) ? values : null;
    }

    /// <summary>False once more than <see cref="MaxValues"/> values are collected.</summary>
    /// <remarks>A key that appears twice in one object keeps its last value, as deserialising the document does.</remarks>
    private static bool Collect(JsonElement element, string path, AuditJsonDiffAttribute options, Dictionary<string, Value> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object when element.EnumerateObject().Any():
                foreach (var member in element.EnumerateObject())
                {
                    var memberPath = $"{path}/{EscapeKey(member.Name)}";
                    if (options.RedactedKeys.Contains(member.Name, StringComparer.Ordinal))
                    {
                        if (!Add(values, memberPath, new Value(member.Value.ValueKind, member.Value.GetRawText(), Redacted: true)))
                            return false;
                    }
                    else if (!Collect(member.Value, memberPath, options, values))
                    {
                        return false;
                    }
                }

                return true;
            case JsonValueKind.Array when element.GetArrayLength() > 0:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (!Collect(item, $"{path}[{index++}]", options, values))
                        return false;
                }

                return true;
            case JsonValueKind.String:
                return Add(values, path, new Value(JsonValueKind.String, element.GetString()!, Redacted: false));
            default:
                return Add(values, path, new Value(element.ValueKind, element.GetRawText(), Redacted: false));
        }
    }

    private static bool Add(Dictionary<string, Value> values, string path, Value value)
    {
        values[path] = value;
        return values.Count <= MaxValues;
    }

    private static string EscapeKey(string key) => key.Replace("~", "~0").Replace("/", "~1").Replace("[", "~2");
}
