using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Interceptors;

/// <summary>The audit forms of an <see cref="AuditJsonDiffAttribute"/> column.</summary>
internal static class AuditJsonDiff
{
    /// <summary>
    /// Adds an <c>old</c>/<c>new</c> entry to <paramref name="changes"/> for each leaf of the two documents
    /// that differs. Leaves are compared before long strings are shortened, so a change inside one is kept.
    /// </summary>
    internal static void AddChangedLeaves(
        IDictionary<string, object> changes, string property, string? oldJson, string? newJson)
    {
        var before = Leaves(property, oldJson);
        var after = Leaves(property, newJson);

        foreach (var path in before.Keys.Concat(after.Keys).Distinct())
        {
            var oldLeaf = before.GetValueOrDefault(path);
            var newLeaf = after.GetValueOrDefault(path);
            if (JsonNode.DeepEquals(oldLeaf, newLeaf))
                continue;

            changes[path] = new Dictionary<string, object?>
            {
                ["old"] = Bounded(oldLeaf),
                ["new"] = Bounded(newLeaf)
            };
        }
    }

    /// <summary>The document as a snapshot records it: whole, with each long string replaced by its length.</summary>
    internal static string? Snapshot(string? json) =>
        json is null ? null : Bounded(Parse(json))?.ToJsonString();

    private static Dictionary<string, JsonNode?> Leaves(string property, string? json)
    {
        var leaves = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (json is not null)
            Collect(Parse(json), property, leaves);
        return leaves;
    }

    private static void Collect(JsonNode? node, string path, Dictionary<string, JsonNode?> leaves)
    {
        switch (node)
        {
            case JsonObject obj when obj.Count > 0:
                foreach (var (key, child) in obj)
                    Collect(child, $"{path}.{key}", leaves);
                break;
            case JsonArray array when array.Count > 0:
                for (var i = 0; i < array.Count; i++)
                    Collect(array[i], $"{path}[{i}]", leaves);
                break;
            default:
                leaves[path] = node;
                break;
        }
    }

    /// <summary>A value that is not JSON is recorded as the string it is.</summary>
    private static JsonNode? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return JsonValue.Create(json);
        }
    }

    private static JsonNode? Bounded(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Bounded(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Bounded).ToArray()),
        JsonValue value when value.GetValueKind() == JsonValueKind.String
                             && value.GetValue<string>() is { Length: > AuditJsonDiffAttribute.MaxStringLength } text =>
            JsonValue.Create($"[{text.Length} characters]"),
        _ => node.DeepClone()
    };
}
