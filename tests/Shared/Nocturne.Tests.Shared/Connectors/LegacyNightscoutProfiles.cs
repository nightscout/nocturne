using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>
///     A Nightscout site's profile routes as cgm-remote-monitor serves them. <c>/api/v1/profile</c>
///     answers the newest <c>count</c> documents by <c>startDate</c>, 10 when the request names none
///     (<c>PROFILES_DEFAULT_COUNT</c>). <c>/api/v1/profiles</c> filters by <c>find[startDate]</c>,
///     comparing the stored string with the bound, and without a filter keeps the last four days
///     (<c>query.js</c> <c>enforceDateFilter</c>). Every other path answers an empty array.
/// </summary>
/// <param name="documents">The site's profile documents: an <c>_id</c> and a <c>startDate</c> each.</param>
/// <param name="servesProfilesRoute">Whether the site has <c>/api/v1/profiles</c>; one that does not answers it with a 404.</param>
/// <param name="ignoresFilter">Whether <c>/api/v1/profiles</c> serves the newest whatever the request filters by.</param>
public sealed class LegacyNightscoutProfiles(
    IReadOnlyList<(string Id, string StartDate)> documents,
    bool servesProfilesRoute = true,
    bool ignoresFilter = false)
{
    private const int DefaultCount = 10;

    /// <summary>Every request path with its query, in order.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>
    ///     <paramref name="count"/> documents, one per settings change, nine days apart from
    ///     <paramref name="from"/>, oldest first.
    /// </summary>
    public static IReadOnlyList<(string Id, string StartDate)> History(int count, DateTime from) =>
        [.. Enumerable.Range(0, count).Select(i => ($"{i:x24}", Iso(from.AddDays(9.0 * i))))];

    public static string Iso(DateTime at) => at.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public HttpResponseMessage Answer(Uri uri)
    {
        Requests.Add(uri.PathAndQuery);
        var query = Query(uri);
        var path = uri.AbsolutePath;

        if (path.EndsWith("/api/v1/profile.json", StringComparison.Ordinal) || path.EndsWith("/api/v1/profile", StringComparison.Ordinal))
            return Json(Newest(documents, CountOf(query) ?? DefaultCount));

        if (path.EndsWith("/api/v1/profiles.json", StringComparison.Ordinal) || path.EndsWith("/api/v1/profiles", StringComparison.Ordinal))
        {
            if (!servesProfilesRoute)
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Cannot GET " + path) };

            var matching = documents.Where(d => ignoresFilter || Matches(d.StartDate, query)).ToList();
            return Json(Newest(matching, CountOf(query) ?? int.MaxValue));
        }

        return Json([]);
    }

    private static bool Matches(string startDate, IReadOnlyDictionary<string, string> query)
    {
        var bounds = query.Where(q => q.Key.StartsWith("find[startDate][", StringComparison.Ordinal)).ToList();
        if (bounds.Count == 0)
            return string.CompareOrdinal(startDate, Iso(DateTime.UtcNow.AddDays(-4))) >= 0;

        return bounds.All(bound =>
        {
            var value = Iso(DateTimeOffset.Parse(bound.Value, CultureInfo.InvariantCulture).UtcDateTime);
            var order = string.CompareOrdinal(startDate, value);
            return bound.Key switch
            {
                "find[startDate][$lte]" => order <= 0,
                "find[startDate][$lt]" => order < 0,
                "find[startDate][$gte]" => order >= 0,
                "find[startDate][$gt]" => order > 0,
                _ => false,
            };
        });
    }

    private static IEnumerable<(string Id, string StartDate)> Newest(
        IEnumerable<(string Id, string StartDate)> from, int count) =>
        from.OrderByDescending(d => d.StartDate, StringComparer.Ordinal).Take(count);

    private static int? CountOf(IReadOnlyDictionary<string, string> query) =>
        query.TryGetValue("count", out var raw) && int.TryParse(raw, out var n) && n > 0 ? n : null;

    private static Dictionary<string, string> Query(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0]),
                pair => pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "",
                StringComparer.Ordinal);

    private static HttpResponseMessage Json(IEnumerable<(string Id, string StartDate)> page) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(page.Select(d => new
                {
                    _id = d.Id,
                    defaultProfile = "Default",
                    startDate = d.StartDate,
                    mills = DateTimeOffset.Parse(d.StartDate, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds(),
                    units = "mg/dl",
                    store = new Dictionary<string, object>
                    {
                        ["Default"] = new
                        {
                            dia = 6,
                            timezone = "UTC",
                            units = "mg/dl",
                            basal = new[] { new { time = "00:00", value = 0.8, timeAsSeconds = 0 } },
                            carbratio = new[] { new { time = "00:00", value = 10, timeAsSeconds = 0 } },
                            sens = new[] { new { time = "00:00", value = 40, timeAsSeconds = 0 } },
                            target_low = new[] { new { time = "00:00", value = 100, timeAsSeconds = 0 } },
                            target_high = new[] { new { time = "00:00", value = 120, timeAsSeconds = 0 } },
                        },
                    },
                })),
                Encoding.UTF8,
                "application/json"),
        };
}
