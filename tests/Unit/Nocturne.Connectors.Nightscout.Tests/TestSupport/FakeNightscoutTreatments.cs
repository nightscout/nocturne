using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nocturne.Connectors.Nightscout.Tests.TestSupport;

/// <summary>
/// The treatments collection of a cgm-remote-monitor instance, storing what it is sent as
/// <c>lib/server/treatments.js</c> does at 15.0.8 (<c>UUID_HANDLING</c> on) or at 15.0.6.
/// </summary>
/// <remarks>
/// <para>
/// 15.0.8: a string <c>_id</c> that is not an ObjectId moves to an empty <c>identifier</c> and is
/// dropped, and a 24-hex one becomes an ObjectId. A document carrying an <c>identifier</c> replaces
/// the one matching <c>$or: [{identifier}, {_id: identifier}]</c>, whose <c>_id</c> arm compares a
/// string and so never matches an ObjectId, and keeps that document's <c>_id</c> or mints one; else
/// one with its <c>_id</c>; else by <c>created_at</c> and <c>eventType</c>. POST and PUT upsert alike.
/// </para>
/// <para>
/// 15.0.6: a POST replaces the document matching <c>created_at</c> and <c>eventType</c> with the one
/// sent, <c>_id</c> included as a string, which is an error when that <c>_id</c> differs from the
/// stored one, and inserts it when none matches, which is a duplicate-key error when its <c>_id</c>
/// is taken. A PUT saves under <c>new ObjectID(_id)</c>, which a string <c>_id</c> never equals; with
/// no <c>_id</c> that mints one, and with one that is neither 24-hex nor 12 characters it throws, a
/// 500.
/// </para>
/// <para>
/// Every version keeps <c>identifier</c> as sent and answers <c>find[identifier]</c> (equal to, or
/// <c>[$in]</c>) within <c>query.js</c>'s default four-day <c>created_at</c> window unless the find
/// bounds <c>created_at</c> itself. A find naming <c>_id</c> skips that window
/// (<c>updateIdQuery</c>):
/// <list type="bullet">
/// <item><c>find[_id]=v</c>: a 24-hex value is cast to an ObjectId, so it never matches a string
/// <c>_id</c>. Up to 15.0.6 any other value goes through <c>ObjectID(v)</c> too: 12 characters are
/// taken as its bytes, matching nothing stored here, and anything else throws, a 500. From 15.0.7 a
/// uuid matches <c>identifier</c> or a string <c>_id</c>, and any other value a string <c>_id</c>.</item>
/// <item><c>find[_id][$in][n]=v</c>: up to 15.0.6 an object is never cast, so every value matches a
/// string <c>_id</c> only. From 15.0.7 each 24-hex value is cast to an ObjectId and any other is
/// compared as a string.</item>
/// <item><c>find[_id][$regex]=p</c>: a pattern is not 24-hex, so no version casts it, and MongoDB matches it with a
/// string <c>_id</c> only.</item>
/// </list>
/// The query parser of either version makes an object of a list of more than 20 values, which <c>[$in]</c> refuses, a 500.
/// A find on <c>id</c> (equal to, or <c>[$in]</c>) matches that field. Reads serve an ObjectId as
/// lowercase hex, as a string <c>_id</c> is served, newest <c>created_at</c> first, and honour
/// <c>count</c>. A treatment whose <c>created_at</c> is missing or not a date is outside every
/// <c>created_at</c> bound and served last. A collection is
/// read at <c>/api/v1/</c> and its name, with or without <c>.json</c>. Every other collection is empty, and a read of any
/// other path is a 404.
/// </para>
/// <para>
/// With <paramref name="collection"/> <c>entries</c> it answers the finds of that collection instead, whose bounds
/// and default window are on <c>date</c> in Unix milliseconds. <c>activity</c>
/// is read as treatments are. The writes above are those of treatments alone.
/// </para>
/// <para>
/// A document seeded with <c>asObjectId: false</c> keeps a string <c>_id</c>, as 15.0.6 stored the one
/// a client sent. Under 15.0.8 a 24-hex one is then found by <c>find[_id][$regex]</c> alone, as at 15.0.7
/// and 15.0.8, which have no <c>matchEitherForm</c>.
/// </para>
/// </remarks>
internal sealed class FakeNightscoutTreatments(string version, string collection = "treatments") : HttpMessageHandler
{
    private static readonly Regex CollectionPath = new(@"^/api/v1/([a-z]+)(?:\.json)?$");
    private static readonly string[] Collections = ["entries", "treatments", "activity", "devicestatus", "profile", "profiles", "food"];
    private readonly bool _isEntries = collection == "entries";
    private readonly string _timeField = collection == "entries" ? "date" : "created_at";
    private static readonly Regex ObjectIdShape = new("^[0-9a-fA-F]{24}$");
    private int _minted;

    /// <summary>A stored document, with whether its <c>_id</c> is an ObjectId or a string.</summary>
    public sealed record Stored(string Id, bool IsObjectId, JsonObject Document);

    public List<Stored> Documents { get; } = [];

    public int Refusals { get; private set; }

    /// <summary>Every find of its collection the upstream was asked, in order.</summary>
    public List<Uri> Reads { get; } = [];

    /// <summary>The path of every read of a collection this one does not serve, in order.</summary>
    public List<string> OtherReads { get; } = [];

    /// <summary>The finds that named an id rather than reading a time range, as unescaped queries.</summary>
    public IEnumerable<string> IdReads => Reads
        .Select(uri => Uri.UnescapeDataString(uri.Query.TrimStart('?')))
        .Where(NamesAnId);

    /// <summary>When set, the status every find naming an id answers with.</summary>
    public HttpStatusCode? IdReadAnswer { get; set; }

    /// <summary>Finds whose unescaped query this matches find nothing, as a source that cannot answer them.</summary>
    public Func<string, bool>? FindsNothing { get; set; }

    /// <summary>Finds whose unescaped query this matches answer 502, as a proxy in front of a failing source.</summary>
    public Func<string, bool>? FailsWithBadGateway { get; set; }

    /// <summary>Finds whose unescaped query this matches never answer, as a request that ran out of time.</summary>
    public Func<string, bool>? TimesOut { get; set; }

    /// <summary>Runs before each find is answered, with its unescaped query and the request's token.</summary>
    public Func<string, CancellationToken, Task>? BeforeAnswer { get; set; }

    /// <summary>Finds whose unescaped query this matches are answered as if they named no id, as by a source that ignores the filter.</summary>
    public Func<string, bool>? IgnoresIds { get; set; }

    /// <summary>The method of every write the upstream was sent, in order.</summary>
    public List<HttpMethod> Writes { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method == HttpMethod.Get)
        {
            var asked = CollectionPath.Match(request.RequestUri!.AbsolutePath).Groups[1].Value;
            if (asked != collection)
            {
                OtherReads.Add(request.RequestUri!.AbsolutePath);
                return Collections.Contains(asked)
                    ? Json(HttpStatusCode.OK, new JsonArray())
                    : Json(HttpStatusCode.NotFound, new JsonObject());
            }

            Reads.Add(request.RequestUri!);
            var query = Uri.UnescapeDataString(request.RequestUri!.Query.TrimStart('?'));
            if (BeforeAnswer is { } before)
                await before(query, ct);
            if (IdReadAnswer is { } answer && NamesAnId(query))
                return Json(answer, new JsonObject());
            if (TimesOut?.Invoke(query) == true)
                throw new TaskCanceledException("The request timed out.");
            if (FailsWithBadGateway?.Invoke(query) == true)
                return Json(HttpStatusCode.BadGateway, new JsonObject());
            if (FindsNothing?.Invoke(query) == true)
                return Json(HttpStatusCode.OK, new JsonArray());

            var found = Find(request.RequestUri!);
            return found is null
                ? Json(HttpStatusCode.InternalServerError, new JsonObject { ["message"] = "Argument passed in must be a string of 12 bytes or a string of 24 hex characters" })
                : Json(HttpStatusCode.OK, new JsonArray([.. found.Select(d => d.DeepClone())]));
        }

        Writes.Add(request.Method);

        if (request.Method == HttpMethod.Delete)
        {
            // DELETE /treatments/:id casts the id to an ObjectId, which a string _id never equals.
            var last = request.RequestUri!.AbsolutePath.Split('/')[^1];
            var removed = last == "treatments"
                ? Find(request.RequestUri!) ?? []
                : [.. Documents.Where(d => d.IsObjectId && d.Id == last).Select(d => d.Document)];
            Documents.RemoveAll(d => removed.Contains(d.Document));
            return Json(HttpStatusCode.OK, new JsonObject { ["n"] = removed.Count });
        }

        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
        var docs = body is JsonArray array ? array.Select(d => d!.AsObject()).ToList() : [body.AsObject()];
        foreach (var doc in docs)
        {
            var refused = version == "15.0.8"
                ? Upsert1508(doc)
                : request.Method == HttpMethod.Put ? Save1506(doc) : Upsert1506(doc);
            if (refused)
            {
                Refusals++;
                return Json(HttpStatusCode.InternalServerError, new JsonObject { ["message"] = "Mongo Error" });
            }
        }

        return Json(HttpStatusCode.OK, new JsonArray());
    }

    /// <summary>The clock the default <c>created_at</c> window of a find is taken from.</summary>
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// A find, bounded as <c>lib/server/query.js</c> bounds it: a find naming neither <c>_id</c>,
    /// <c>created_at</c> nor <c>dateString</c> only sees <c>created_at</c> in the last four days
    /// (<c>enforceDateFilter</c>, <c>deltaAgo = TWO_DAYS * 2</c>).
    /// </summary>
    /// <returns>The documents found, or null where the upstream throws building the query.</returns>
    private List<JsonObject>? Find(Uri uri)
    {
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Select(p => (Key: Uri.UnescapeDataString(p[0]), Value: Uri.UnescapeDataString(p.ElementAtOrDefault(1) ?? "")))
            .ToList();
        var find = query.Where(p => p.Key.StartsWith("find[", StringComparison.Ordinal)).ToList();
        if (IgnoresIds?.Invoke(Uri.UnescapeDataString(uri.Query.TrimStart('?'))) == true)
            find.RemoveAll(p => NamesAnId(p.Key));
        var count = query.Where(p => p.Key == "count").Select(p => int.Parse(p.Value)).DefaultIfEmpty(int.MaxValue).First();

        var timeKey = $"find[{_timeField}]";
        var bounds = find.Where(p => p.Key.StartsWith(timeKey, StringComparison.Ordinal))
            .Select(p => (Op: p.Key[timeKey.Length..], At: _isEntries
                ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(p.Value, CultureInfo.InvariantCulture))
                : DateTimeOffset.Parse(p.Value)))
            .ToList();
        if (bounds.Count == 0 && !find.Any(p => p.Key.StartsWith("find[_id]", StringComparison.Ordinal) || p.Key.StartsWith("find[dateString]", StringComparison.Ordinal)))
            bounds.Add(("[$gte]", Now - TimeSpan.FromDays(4)));

        if (find.Where(p => p.Key.Contains("[$in]", StringComparison.Ordinal))
            .GroupBy(p => p.Key[..p.Key.IndexOf("[$in]", StringComparison.Ordinal)]).Any(list => list.Count() > 20))
            return null;

        var identifiers = find
            .Where(p => p.Key == "find[identifier]" || p.Key.StartsWith("find[identifier][$in]", StringComparison.Ordinal))
            .Select(p => p.Value)
            .ToList();
        var clientIds = find
            .Where(p => p.Key == "find[id]" || p.Key.StartsWith("find[id][$in]", StringComparison.Ordinal))
            .Select(p => p.Value)
            .ToList();
        var id = find.Where(p => p.Key == "find[_id]").Select(p => p.Value).FirstOrDefault();
        if (id is not null && version != "15.0.8" && !ObjectIdShape.IsMatch(id) && id.Length != 12)
            return null;
        var idIn = find.Where(p => p.Key.StartsWith("find[_id][$in]", StringComparison.Ordinal)).Select(p => p.Value).ToList();
        var idPattern = find.Where(p => p.Key == "find[_id][$regex]").Select(p => p.Value).FirstOrDefault();
        return Documents
            .Where(d => idPattern is null || (!d.IsObjectId && Regex.IsMatch(d.Id, idPattern)))
            .Where(d => (id is null || IdMatches(d, id)) && (idIn.Count == 0 || idIn.Any(v => IdInMatches(d, v))))
            .Select(d => d.Document)
            .Where(d =>
                (identifiers.Count == 0 || identifiers.Contains((string?)d["identifier"] ?? ""))
                && (clientIds.Count == 0 || clientIds.Contains((string?)d["id"] ?? ""))
                && bounds.All(b => TimeOf(d) is { } at && InBound(at, b.Op, b.At)))
            .OrderByDescending(TimeOf)
            .Take(count)
            .ToList();
    }

    private static readonly Regex UuidShape = new("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");

    /// <summary><c>updateIdQuery</c> for a plain <c>find[_id]</c>, once 15.0.6 has not thrown on it.</summary>
    private bool IdMatches(Stored stored, string id)
    {
        if (ObjectIdShape.IsMatch(id))
            return stored.IsObjectId && stored.Id == id.ToLowerInvariant();
        if (version != "15.0.8")
            return false;
        if (UuidShape.IsMatch(id) && (string?)stored.Document["identifier"] == id)
            return true;
        return !stored.IsObjectId && stored.Id == id;
    }

    /// <summary><c>updateIdQuery</c> for one value of <c>find[_id][$in]</c>.</summary>
    private bool IdInMatches(Stored stored, string value) =>
        version == "15.0.8" && ObjectIdShape.IsMatch(value)
            ? stored.IsObjectId && stored.Id == value.ToLowerInvariant()
            : !stored.IsObjectId && stored.Id == value;

    private DateTimeOffset? TimeOf(JsonObject document)
    {
        if (_isEntries)
            return document["date"] is JsonValue value && value.TryGetValue<long>(out var mills)
                ? DateTimeOffset.FromUnixTimeMilliseconds(mills)
                : null;
        return DateTimeOffset.TryParse((string?)document["created_at"], out var at) ? at : null;
    }

    private static bool InBound(DateTimeOffset at, string op, DateTimeOffset bound) => op switch
    {
        "[$gte]" => at >= bound,
        "[$gt]" => at > bound,
        "[$lte]" => at <= bound,
        "[$lt]" => at < bound,
        _ => throw new NotSupportedException($"A time bound {op}"),
    };

    /// <summary>Stores <paramref name="doc"/> under a string or ObjectId <c>_id</c>, as a client other than Nocturne would.</summary>
    public void Seed(JsonObject doc, bool asObjectId) =>
        Documents.Add(new Stored((string)doc["_id"]!, asObjectId, doc));

    /// <summary>Seeds a document of <paramref name="createdAt"/> under <paramref name="id"/>.</summary>
    public JsonObject Add(string id, DateTimeOffset createdAt, Action<JsonObject> fill, bool asObjectId = true)
    {
        var doc = new JsonObject { ["_id"] = id };
        MoveTo(doc, createdAt);
        fill(doc);
        Seed(doc, asObjectId);
        return doc;
    }

    /// <summary>Gives <paramref name="document"/> the time <paramref name="at"/>, in every field its collection keeps it in.</summary>
    public void MoveTo(JsonObject document, DateTimeOffset at)
    {
        document[_isEntries ? "dateString" : "created_at"] =
            at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        if (_isEntries)
            document["date"] = at.ToUnixTimeMilliseconds();
    }

    /// <summary>Changes the treatment stored under <paramref name="id"/> in place, as an upsert keeping its <c>_id</c> does.</summary>
    public void Edit(string id, Action<JsonObject> edit) => edit(Documents.Single(d => d.Id == id).Document);

    public void Remove(string id) => Documents.RemoveAll(d => d.Id == id);

    private static bool NamesAnId(string query) =>
        query.Contains("find[_id]", StringComparison.Ordinal)
        || query.Contains("find[id]", StringComparison.Ordinal)
        || query.Contains("find[identifier]", StringComparison.Ordinal);

    private bool Upsert1508(JsonObject doc)
    {
        string? id = null;
        var idIsObjectId = false;
        if (doc["_id"]?.GetValue<string>() is { } sentId)
        {
            if (ObjectIdShape.IsMatch(sentId))
                (id, idIsObjectId) = (sentId.ToLowerInvariant(), true);
            else if (doc["identifier"] is null)
                doc["identifier"] = sentId;
            doc.Remove("_id");
        }

        Stored? existing;
        if (doc["identifier"]?.GetValue<string>() is { Length: > 0 } identifier)
        {
            (id, idIsObjectId) = (null, false);
            existing = Documents.FirstOrDefault(d =>
                (string?)d.Document["identifier"] == identifier || (!d.IsObjectId && d.Id == identifier));
        }
        else if (id is not null)
        {
            existing = Documents.FirstOrDefault(d => d.IsObjectId && d.Id == id);
        }
        else
        {
            existing = Documents.FirstOrDefault(d => SameTimeAndType(d.Document, doc));
        }

        Replace(existing, doc, existing?.Id ?? id ?? Mint(), existing?.IsObjectId ?? (id is null || idIsObjectId));
        return false;
    }

    private bool Upsert1506(JsonObject doc)
    {
        var existing = Documents.FirstOrDefault(d => SameTimeAndType(d.Document, doc));
        var sentId = doc["_id"]?.GetValue<string>();
        if (existing is not null)
        {
            if (sentId is not null && (existing.IsObjectId || existing.Id != sentId))
                return true;
            Replace(existing, doc, existing.Id, existing.IsObjectId);
            return false;
        }

        if (sentId is not null && Documents.Any(d => !d.IsObjectId && d.Id == sentId))
            return true;

        Replace(null, doc, sentId ?? Mint(), sentId is null);
        return false;
    }

    private bool Save1506(JsonObject doc)
    {
        var sent = doc["_id"]?.GetValue<string>();
        if (sent is null)
        {
            Replace(null, doc, Mint(), true);
            return false;
        }

        if (!ObjectIdShape.IsMatch(sent))
            return true;

        var id = sent.ToLowerInvariant();
        var existing = Documents.FirstOrDefault(d => d.IsObjectId && d.Id == id);
        Replace(existing, doc, id, true);
        return false;
    }

    private void Replace(Stored? existing, JsonObject doc, string id, bool isObjectId)
    {
        if (existing is not null)
            Documents.Remove(existing);
        doc["_id"] = id;
        Documents.Add(new Stored(id, isObjectId, doc));
    }

    private static bool SameTimeAndType(JsonObject a, JsonObject b) =>
        DateTimeOffset.Parse((string)a["created_at"]!) == DateTimeOffset.Parse((string)b["created_at"]!)
        && (string?)a["eventType"] == (string?)b["eventType"];

    private string Mint() => $"66b0000000000000{_minted++:x8}";

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
