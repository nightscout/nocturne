using System.Runtime.InteropServices;
using System.Text.Json;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

/// <summary>
///     Reads a Nightscout site's profile documents. Legacy Nightscout serves only its newest 10
///     (<c>PROFILES_DEFAULT_COUNT</c>) to <c>/api/v1/profile</c> without a <c>count</c>, and Loop,
///     Trio and AAPS upload a whole document on each settings change, so that read holds only the
///     last few weeks or months of a long history.
/// </summary>
/// <remarks>
///     The full history is paged through <c>/api/v1/profiles</c>, newest <c>startDate</c> first.
///     That route filters by <c>find[startDate]</c>, and without a filter it serves only the last
///     four days, so even the first page names a bound. The site rewrites the bound to an ISO
///     string and compares it with the stored <c>startDate</c> as a string. Each next page is bounded
///     with <c>$lte</c> the oldest <c>startDate</c> of the last one, so documents that share it on
///     both sides of a page break are read again and dropped by <c>_id</c> rather than skipped. A
///     site without the route (it answers 404), whose route serves nothing, or whose pages do not reach the
///     end (a full page of one <c>startDate</c>, or a route that ignores the bound) is read through
///     <c>/api/v1/profile.json</c> with a <c>count</c> that holds any real history.
/// </remarks>
public static class NightscoutProfileHistory
{
    /// <summary>The newest 10 documents: what a sync that already holds the history reads.</summary>
    public const string LatestPath = "api/v1/profile.json";

    public const int PageSize = 100;

    /// <summary>The <c>count</c> of the read for a site that cannot page.</summary>
    public const int UnpagedCount = 10_000;

    /// <summary>
    ///     The most text of one history that is kept. The documents that <see cref="UnpagedCount"/> allows are about
    ///     200 MB when each is as long as a real one with many schedules (20 KB).
    /// </summary>
    internal const long MaxBytes = 256 * 1024 * 1024;

    /// <summary>The first page's bound: later than any document's <c>startDate</c>.</summary>
    internal const string Newest = "3000-01-01T00:00:00.000Z";

    public static string PagePath(string startDateAtOrBefore) =>
        $"api/v1/profiles.json?count={PageSize}&find[startDate][$lte]={Uri.EscapeDataString(startDateAtOrBefore)}";

    public static string UnpagedPath => $"api/v1/profile.json?count={UnpagedCount}";

    /// <summary>What a read of the whole history brought.</summary>
    /// <param name="Documents">The profile documents, newest first.</param>
    /// <param name="Cut">Why older ones can be missing: the read without pages, sent since the pages did not reach the end, failed.</param>
    public sealed record History(IReadOnlyList<JsonElement> Documents, Exception? Cut = null);

    /// <summary>
    ///     The profile documents the site holds, or <c>null</c> when it serves profiles on neither route.
    ///     The pages end at <see cref="UnpagedCount"/> documents or <see cref="MaxBytes"/>, with the newest ones.
    /// </summary>
    /// <param name="read">
    ///     Reads one path relative to the site. Answers <c>null</c> when the site has no such route;
    ///     any other failure is the caller's to throw or to answer as no route.
    /// </param>
    /// <param name="cancellationToken">Ends the read.</param>
    /// <param name="cutAt">Told how many documents were read when the read ended at the most it keeps.</param>
    public static async Task<History?> ReadAllAsync(
        Func<string, CancellationToken, Task<JsonElement[]?>> read,
        CancellationToken cancellationToken,
        Action<int>? cutAt = null)
    {
        var documents = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var bound = Newest;
        var bytes = 0L;

        while (documents.Count < UnpagedCount && bytes < MaxBytes)
        {
            var page = await read(PagePath(bound), cancellationToken);
            if (page is null && documents.Count == 0)
                return await UnpagedAsync();
            if (page is null)
                break;

            var unseen = page.Where(document => UpstreamText.Of(document, "_id") is not { } id || seen.Add(id)).ToList();
            documents.AddRange(unseen);
            bytes += unseen.Sum(document => (long)JsonMarshal.GetRawUtf8Value(document).Length);

            if (page.Length < PageSize)
                return documents.Count > 0 ? new History(documents) : await UnpagedAsync();

            // From the same bound the site serves the same page again.
            if (unseen.Count == 0 || UpstreamText.Of(page[^1], "startDate") is not { } oldest || oldest == bound)
                break;

            bound = oldest;
        }

        if (documents.Count >= UnpagedCount || bytes >= MaxBytes)
        {
            cutAt?.Invoke(documents.Count);
            return new History(documents);
        }

        IReadOnlyList<JsonElement> whole;
        try
        {
            whole = await read(UnpagedPath, cancellationToken) ?? [];
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            return new History(documents, ex);
        }

        var served = whole.Select(document => UpstreamText.Of(document, "_id")).ToHashSet(StringComparer.Ordinal);
        return new History(whole.Count == 0
            ? documents
            : [.. whole, .. documents.Where(document => UpstreamText.Of(document, "_id") is { } id && !served.Contains(id))]);

        async Task<History?> UnpagedAsync() =>
            await read(UnpagedPath, cancellationToken) is { } all ? new History(all) : null;
    }
}
