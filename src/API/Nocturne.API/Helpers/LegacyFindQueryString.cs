using System.Text.Json;
using Microsoft.Extensions.Primitives;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Helpers;

/// <summary>
/// Resolves a v1 find from a request that may carry it in either wire form.
/// </summary>
/// <remarks>
/// Legacy clients send <c>find[field]=…</c> query-string filters, which never bind to a
/// <c>[FromQuery] string? find</c> parameter; the whole query string is the find in that case.
/// </remarks>
public static class LegacyFindQueryString
{
    /// <summary>
    /// The raw query string (without <c>?</c>) when it carries <c>find[…]</c> parameters,
    /// otherwise <paramref name="boundFind"/>.
    /// </summary>
    public static string? Resolve(HttpRequest? request, string? boundFind)
    {
        var queryString = request?.QueryString.ToString() ?? string.Empty;
        if (queryString.StartsWith('?'))
            queryString = queryString[1..];

        if (CarriesFindKeys(queryString))
            return queryString;

        return string.IsNullOrEmpty(boundFind) ? null : boundFind;
    }

    /// <summary>
    /// <c>false</c> when <paramref name="find"/> parses to no conditions: absent, <c>{}</c>, a query
    /// string with no <c>find[…]</c> key, or one the parser cannot read. A legacy bulk delete refuses
    /// such a find rather than reading it as a request to delete everything, and the decomposers
    /// refuse it too through <see cref="FindQuery.IsEmpty"/>.
    /// </summary>
    public static bool HasConditions(string? find) => !FindQuery.Parse(find).IsEmpty;

    /// <summary>
    /// <c>true</c> when <paramref name="find"/> is a query string with <c>find[…]</c> keys of which the
    /// parser can read none, so it names no condition.
    /// </summary>
    public static bool IsUnreadableQueryString(string? find) =>
        find is not null && CarriesFindKeys(find) && FindQuery.Parse(find).IsEmpty;

    public static bool HasTwoFilters(IQueryCollection query) =>
        query.Count is 2 or 3 && query.All(pair => pair.Value.Count == 1)
        && query.Keys.Count(key => key.StartsWith("find[", StringComparison.Ordinal)) == 2
        && (query.Count == 2 || query.ContainsKey("token") || query.ContainsKey("secret") || query.ContainsKey("access_token"));

    /// <summary>
    /// <paramref name="find"/> with <paramref name="type"/> as its <c>find[type]</c>. Nightscout's
    /// <c>prepReqModel</c> replaces <c>find.type</c> wholesale with the path model, operators included. A JSON
    /// find, which Nightscout does not read, keeps its own condition on <c>type</c> as well.
    /// </summary>
    public static string WithType(string? find, string type)
    {
        if (find?.Trim() is not { } json || !json.StartsWith('{') || !json.EndsWith('}'))
            return $"{WithoutType(find)}&find[type]={Uri.EscapeDataString(type)}";

        var members = json[1..^1].TrimEnd();
        return $"{{{members}{(members.Length > 0 ? "," : "")}\"type\":{JsonSerializer.Serialize(type)}}}";
    }

    /// <summary>The query string without its <c>find[type]...</c> parameters.</summary>
    public static string WithoutType(string? queryString) =>
        string.Join(
            '&',
            (queryString ?? "")
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(pair =>
                    !Uri.UnescapeDataString(pair.Split('=', 2)[0])
                        .StartsWith("find[type]", StringComparison.Ordinal)
                )
        );

    /// <summary>
    /// The parameters as the <c>qs</c> library nests them in Nightscout's <c>req.query</c>:
    /// <c>find[sgv][$gte]=1</c> is <c>{ find: { sgv: { $gte: "1" } } }</c>. As in <c>qs</c>, the segments of a key
    /// past the deepest level stay one name, <c>[x][y]</c>.
    /// </summary>
    public static Dictionary<string, object> ToObject(IEnumerable<KeyValuePair<string, StringValues>> parameters)
    {
        var root = new Dictionary<string, object>();
        foreach (var (key, values) in parameters)
        {
            if (!TrySplitKey(key, out var path))
                continue;

            var isArray = path.Count > 1 && path[^1].Length == 0;
            if (isArray)
                path.RemoveAt(path.Count - 1);

            var node = root;
            foreach (var segment in path[..^1])
            {
                if (!node.TryGetValue(segment, out var child) || child is not Dictionary<string, object> next)
                    node[segment] = next = new Dictionary<string, object>();
                node = next;
            }
            node[path[^1]] = isArray || values.Count > 1 ? values.ToArray() : values.ToString();
        }

        return root.ToDictionary(e => e.Key, e => IndexedKeysToArrays(e.Value));
    }

    /// <summary>The name and bracketed segments of a parameter's key; false for one whose brackets do not close.</summary>
    private static bool TrySplitKey(string key, out List<string> path)
    {
        var bracket = key.IndexOf('[');
        path = [bracket < 0 ? key : key[..bracket]];
        if (bracket < 0)
            return true;
        if (bracket == 0 || FindQuery.SplitFindKey("find" + key[bracket..]) is not { } segments)
            return false;

        path.AddRange(segments.Take(MaxNestedSegments));
        if (segments.Count > MaxNestedSegments)
            path.Add(string.Concat(segments.Skip(MaxNestedSegments).Select(s => $"[{s}]")));
        return true;
    }

    /// <summary>The bracketed segments of a key that nest: twice what <c>qs</c> nests, and as deep as a JSON find goes.</summary>
    private const int MaxNestedSegments = 10;

    private const int MaxQsArrayIndex = 20;

    private static object IndexedKeysToArrays(object node)
    {
        if (node is not Dictionary<string, object> map)
            return node;

        var converted = map.ToDictionary(e => e.Key, e => IndexedKeysToArrays(e.Value));
        return converted.Count > 0
            && converted.Keys.All(k => k.Length > 0 && k.All(char.IsAsciiDigit) && int.TryParse(k, out var i) && i <= MaxQsArrayIndex)
            ? converted.OrderBy(e => int.Parse(e.Key)).Select(e => e.Value).ToArray()
            : converted;
    }

    private static bool CarriesFindKeys(string queryString) =>
        queryString.Contains("find[") || queryString.Contains("find%5B", StringComparison.OrdinalIgnoreCase);
}
