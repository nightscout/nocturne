namespace Nocturne.API.Services.Peers;

/// <summary>
/// The one form a request's path and query are signed in, so the sender and the receiver arrive at
/// the same text from what each of them holds.
/// </summary>
/// <remarks>
/// The sender holds the path as it will go on the wire. The receiver holds it as the server decoded
/// it, with <c>%3A</c> already a colon. Each path segment is decoded and encoded again the one way
/// <see cref="Uri.EscapeDataString(string)"/> does it, which both starting points reach. Empty
/// segments and a trailing slash are kept: they name different routes. The query is signed as sent,
/// since neither side decodes it.
/// <para>
/// A decoded path must be fully decoded, or two wire paths that route differently would share one
/// signed form: <c>/r/%2541</c> reaches the application as <c>/r/%41</c>, which reads as
/// <c>/r/A</c> to anything that decodes it once more. So the receiver refuses a decoded path that
/// still holds a percent sign (<see cref="IsDecoded"/>). There is no exception for an encoded
/// slash, which the server leaves as it came, in either case of its hex digits: a route between
/// servers carries ids, and never a slash or a percent sign inside a segment.
/// </para>
/// </remarks>
public static class PeerRequestTarget
{
    /// <param name="path">The path, percent-encoded or decoded.</param>
    /// <param name="query">The query with or without its question mark, or null for none.</param>
    public static string Canonical(string path, string? query)
    {
        var segments = path.Split('/').Select(segment => Uri.EscapeDataString(Uri.UnescapeDataString(segment)));
        var signedQuery = query is null or "" or "?" ? string.Empty : query[0] == '?' ? query : "?" + query;
        return string.Join('/', segments) + signedQuery;
    }

    /// <summary>The form of <paramref name="pathAndQuery"/>, a percent-encoded path with its query, if any.</summary>
    public static string Canonical(string pathAndQuery)
    {
        var mark = pathAndQuery.IndexOf('?');
        return mark < 0 ? Canonical(pathAndQuery, null) : Canonical(pathAndQuery[..mark], pathAndQuery[mark..]);
    }

    /// <summary>Whether <paramref name="path"/>, as a server decoded it, has nothing left to decode.</summary>
    public static bool IsDecoded(string path) => !path.Contains('%');
}
