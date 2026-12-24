using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// The entries collection of a cgm-remote-monitor instance: a find bounds `date` in Unix
/// milliseconds, `find[_id]` of a 24-hex value matches that ObjectId and any other value is a 500,
/// `find[_id][$in]` and `find[_id][$regex]` match string ids and so none of these documents, `find[identifier]` (equal to, or
/// `[$in]`) matches that field, and reads serve newest `date` first and honour `count`.
/// </summary>
internal sealed class FakeNightscoutEntries : HttpMessageHandler
{
    private static readonly Regex ObjectIdShape = new("^[0-9a-fA-F]{24}$");

    private readonly List<JsonObject> _documents = [];
    private readonly List<string> _reads = [];

    /// <summary>The finds that named an id, as unescaped queries.</summary>
    public IEnumerable<string> IdReads => _reads.Where(q => q.Contains("find[_id]", StringComparison.Ordinal));

    /// <summary>When set, the status every find naming an id answers with.</summary>
    public HttpStatusCode? IdReadAnswer { get; set; }

    public void Add(string id, DateTimeOffset at, Action<JsonObject> fill)
    {
        var doc = new JsonObject
        {
            ["_id"] = id,
            ["date"] = at.ToUnixTimeMilliseconds(),
            ["dateString"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        };
        fill(doc);
        _documents.Add(doc);
    }

    public void Edit(string id, Action<JsonObject> edit) => edit(_documents.Single(d => (string)d["_id"]! == id));

    public void Remove(string id) => _documents.RemoveAll(d => (string)d["_id"]! == id);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith("/api/v1/entries.json", StringComparison.Ordinal))
            return Task.FromResult(Json(HttpStatusCode.OK, new JsonArray()));

        var query = Uri.UnescapeDataString(request.RequestUri.Query.TrimStart('?'));
        _reads.Add(query);
        var find = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => p.ElementAtOrDefault(1) ?? "");

        var id = find.GetValueOrDefault("find[_id]");
        if (id is not null && IdReadAnswer is { } answer)
            return Task.FromResult(Json(answer, new JsonObject()));
        if (id is not null && !ObjectIdShape.IsMatch(id))
            return Task.FromResult(Json(HttpStatusCode.InternalServerError, new JsonObject()));

        if (find.Keys.Any(k => k.StartsWith("find[_id][$", StringComparison.Ordinal)))
            return Task.FromResult(Json(HttpStatusCode.OK, new JsonArray()));

        string[] identifiers = [.. find.Where(p => p.Key.StartsWith("find[identifier]", StringComparison.Ordinal)).Select(p => p.Value)];

        long? Bound(string op) => find.TryGetValue($"find[date][{op}]", out var v) ? long.Parse(v, CultureInfo.InvariantCulture) : null;
        var (gte, lte, gt, lt) = (Bound("$gte"), Bound("$lte"), Bound("$gt"), Bound("$lt"));
        var count = find.TryGetValue("count", out var c) ? int.Parse(c, CultureInfo.InvariantCulture) : 10;

        var found = _documents
            .Where(d => id is null || (string)d["_id"]! == id)
            .Where(d => identifiers.Length == 0 || identifiers.Contains((string?)d["identifier"]))
            .Where(d =>
            {
                var date = (long)d["date"]!;
                return (gte is null || date >= gte) && (lte is null || date <= lte)
                    && (gt is null || date > gt) && (lt is null || date < lt);
            })
            .OrderByDescending(d => (long)d["date"]!)
            .Take(count)
            .Select(d => d.DeepClone());
        return Task.FromResult(Json(HttpStatusCode.OK, new JsonArray([.. found])));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
