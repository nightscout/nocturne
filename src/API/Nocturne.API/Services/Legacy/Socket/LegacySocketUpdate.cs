using System.Text.Json.Nodes;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// MongoDB's <c>$set</c> and <c>$unset</c> on a stored document, which upstream's socket
/// <c>dbUpdate</c> and <c>dbUpdateUnset</c> apply by <c>_id</c>. A dotted key names a field inside an
/// object, and <c>$set</c> creates the objects on its path that are missing.
/// </summary>
public static class LegacySocketUpdate
{
    /// <summary>The fields a client may not unset, since the server keeps them.</summary>
    public static readonly IReadOnlySet<string> ServerFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "srvModified", "srvCreated",
    };

    /// <summary>
    /// The most segments a path may have: the depth the JSON serializer reads and writes, so a deeper
    /// document could not be stored. MongoDB stops at 100.
    /// </summary>
    public const int MaxSegments = 64;

    /// <summary>The most fields one update may name. A client sends a whole record, which has fewer than 100.</summary>
    public const int MaxFields = 1_000;

    /// <summary>
    /// Whether no part of <paramref name="path"/> is empty. MongoDB refuses one that has an empty part whether
    /// or not the update matches a document; every other refusal is of a document it matched.
    /// </summary>
    public static bool IsPath(string path) => path.Split('.').All(segment => segment.Length > 0);

    /// <summary>
    /// Sets each field of <paramref name="fields"/> on <paramref name="document"/>. False, with the
    /// document unchanged, when a path runs through a value that is not an object, changes the
    /// <c>_id</c>, starts with an operator (<c>$set</c>) or names a position in an array (<c>$</c>, <c>$[]</c>), all of
    /// which MongoDB refuses, or has over <see cref="MaxSegments"/> segments, or when there are over
    /// <see cref="MaxFields"/> fields.
    /// </summary>
    public static bool Set(JsonObject document, JsonObject fields)
    {
        if (fields.Count > MaxFields || fields.Any(field => field.Key.AsSpan().Count('.') >= MaxSegments))
            return false;

        var updated = (JsonObject)document.DeepClone();
        foreach (var (path, value) in fields)
        {
            if (path.StartsWith('$') || NamesPosition(path))
                return false;
            if (NamesId(path) && !(path == IdField && JsonNode.DeepEquals(value, document[IdField])))
                return false;
            if (Parent(updated, path, create: true) is not { } parent)
                return false;
            parent.Object[parent.Key] = value?.DeepClone();
        }

        Replace(document, updated);
        return true;
    }

    /// <summary>
    /// Removes each field <paramref name="paths"/> names that is not a server field; a missing one is
    /// passed over. False, with the document unchanged, when a path names the <c>_id</c> or a position
    /// in an array (<c>$</c>, <c>$[]</c>), which MongoDB refuses to remove, or when there are over
    /// <see cref="MaxFields"/> paths.
    /// </summary>
    public static bool Unset(JsonObject document, IEnumerable<string> paths)
    {
        var removed = paths.Where(path => !ServerFields.Contains(path)).ToList();
        if (removed.Count > MaxFields || removed.Any(path => NamesId(path) || NamesPosition(path)))
            return false;

        foreach (var path in removed)
        {
            if (Parent(document, path, create: false) is { } parent)
                parent.Object.Remove(parent.Key);
        }

        return true;
    }

    /// <summary>
    /// The top-level fields the update of <paramref name="paths"/> named, as <paramref name="updated"/>
    /// now holds them: the fields to set, whole, and the names it no longer holds. A dotted path names the
    /// top-level field it runs through. A <c>$set</c> of a field in <see cref="ServerFields"/> goes
    /// through, as upstream's does; the caller leaves them out of the paths it unsets, as
    /// <see cref="Unset"/> does.
    /// </summary>
    public static (JsonObject Set, IReadOnlyList<string> Unset) NamedBy(JsonObject updated, IEnumerable<string> paths)
    {
        var set = new JsonObject();
        var unset = new List<string>();
        foreach (var name in paths.Select(path => path.Split('.')[0]).Distinct(StringComparer.Ordinal))
        {
            if (updated.TryGetPropertyValue(name, out var value))
                set[name] = value?.DeepClone();
            else
                unset.Add(name);
        }

        return (set, unset);
    }

    private const string IdField = "_id";

    private static bool NamesId(string path) => path == IdField || path.StartsWith(IdField + ".", StringComparison.Ordinal);

    private static bool NamesPosition(string path) => path.Split('.').Any(part => part == "$" || part.StartsWith("$[", StringComparison.Ordinal));

    private static (JsonObject Object, string Key)? Parent(JsonObject document, string path, bool create)
    {
        var segments = path.Split('.');
        var current = document;
        foreach (var segment in segments[..^1])
        {
            var present = current.TryGetPropertyValue(segment, out var node);
            switch (node)
            {
                case JsonObject next:
                    current = next;
                    break;
                case null when create && !present:
                    var created = new JsonObject();
                    current[segment] = created;
                    current = created;
                    break;
                default:
                    return null;
            }
        }

        return (current, segments[^1]);
    }

    private static void Replace(JsonObject document, JsonObject updated)
    {
        document.Clear();
        var fields = updated.ToList();
        updated.Clear();
        foreach (var (key, value) in fields)
            document.Add(key, value);
    }
}
