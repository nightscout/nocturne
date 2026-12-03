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
    /// Sets each field of <paramref name="fields"/> on <paramref name="document"/>. False, with the
    /// document unchanged, when a path runs through a value that is not an object, which MongoDB refuses.
    /// </summary>
    public static bool Set(JsonObject document, JsonObject fields)
    {
        var updated = (JsonObject)document.DeepClone();
        foreach (var (path, value) in fields)
        {
            if (Parent(updated, path, create: true) is not { } parent)
                return false;
            parent.Object[parent.Key] = value?.DeepClone();
        }

        Replace(document, updated);
        return true;
    }

    /// <summary>Removes each field <paramref name="paths"/> names that is not a server field; a missing one is passed over.</summary>
    public static void Unset(JsonObject document, IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(path => !ServerFields.Contains(path)))
        {
            if (Parent(document, path, create: false) is { } parent)
                parent.Object.Remove(parent.Key);
        }
    }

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
        foreach (var (key, value) in updated.ToList())
        {
            updated.Remove(key);
            document[key] = value;
        }
    }
}
