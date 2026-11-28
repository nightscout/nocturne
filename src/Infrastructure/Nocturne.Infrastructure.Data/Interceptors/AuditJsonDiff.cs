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
/// property name alone. A value that is not JSON is recorded under the property name as the JSON string
/// it is.
/// </para>
/// </remarks>
internal static class AuditJsonDiff
{
    internal const int MaxEntries = 200;

    internal const int MaxBytes = 16 * 1024;

    internal const int MaxValueLength = 256;

    private const string RedactedValue = "[redacted]";

    private static readonly JsonSerializerOptions ValueText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static void AddChanges(
        IDictionary<string, object> changes,
        string property,
        AuditJsonDiffAttribute options,
        string? oldJson,
        string? newJson)
    {
        var before = Values(property, oldJson, options);
        var after = Values(property, newJson, options);
        var changed = before.Keys.Concat(after.Keys).Distinct()
            .Where(path => before.GetValueOrDefault(path) != after.GetValueOrDefault(path))
            .ToList();
        if (changed.Count == 0)
            return;

        var entries = changed.ToDictionary(
            path => path,
            path => (object?)new Dictionary<string, string?>
            {
                ["old"] = before.GetValueOrDefault(path)?.Recorded,
                ["new"] = after.GetValueOrDefault(path)?.Recorded
            });

        if (Fits(entries))
        {
            foreach (var (path, entry) in entries)
                changes[path] = entry!;
        }
        else
        {
            changes[property] = $"[{changed.Count} values changed]";
        }
    }

    internal static void AddSnapshot(
        IDictionary<string, object?> snapshot, string property, AuditJsonDiffAttribute options, string? json)
    {
        if (json is null)
        {
            snapshot[property] = null;
            return;
        }

        var values = Values(property, json, options);
        var entries = values.ToDictionary(v => v.Key, v => (object?)v.Value.Recorded);

        if (Fits(entries))
        {
            foreach (var (path, value) in entries)
                snapshot[path] = value;
        }
        else
        {
            snapshot[property] = $"[{values.Count} values]";
        }
    }

    private static bool Fits(Dictionary<string, object?> entries) =>
        entries.Count <= MaxEntries
        && JsonSerializer.SerializeToUtf8Bytes(entries, MutationAuditInterceptor.JsonOptions).Length <= MaxBytes;

    /// <param name="Text">The value's JSON text, or a string's own text, compared to tell a change.</param>
    /// <param name="Recorded">What the audit row records for it.</param>
    private sealed record Value(JsonValueKind Kind, string Text, string Recorded);

    private static Dictionary<string, Value> Values(string property, string? json, AuditJsonDiffAttribute options)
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
            values[property] = StringValue(json);
            return values;
        }

        using (document)
            Collect(document.RootElement, property, options, values);
        return values;
    }

    /// <remarks>A key that appears twice in one object keeps its last value, as deserialising the document does.</remarks>
    private static void Collect(JsonElement element, string path, AuditJsonDiffAttribute options, Dictionary<string, Value> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object when element.EnumerateObject().Any():
                foreach (var member in element.EnumerateObject())
                {
                    var memberPath = $"{path}/{EscapeKey(member.Name)}";
                    if (options.RedactedKeys.Contains(member.Name, StringComparer.Ordinal))
                        values[memberPath] = new Value(member.Value.ValueKind, member.Value.GetRawText(), RedactedValue);
                    else
                        Collect(member.Value, memberPath, options, values);
                }

                break;
            case JsonValueKind.Array when element.GetArrayLength() > 0:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                    Collect(item, $"{path}[{index++}]", options, values);
                break;
            case JsonValueKind.String:
                values[path] = StringValue(element.GetString()!);
                break;
            default:
                var text = element.GetRawText();
                values[path] = new Value(element.ValueKind, text, Bounded(text, text));
                break;
        }
    }

    private static Value StringValue(string text) =>
        new(JsonValueKind.String, text, Bounded(text, JsonSerializer.Serialize(text, ValueText)));

    private static string Bounded(string text, string jsonText) =>
        text.Length <= MaxValueLength
            ? jsonText
            : $"[{text.Length} characters, sha256 {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8]}]";

    private static string EscapeKey(string key) => key.Replace("~", "~0").Replace("/", "~1").Replace("[", "~2");
}
