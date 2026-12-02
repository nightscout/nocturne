namespace Nocturne.API.Services.Peers;

/// <summary>
/// The one form a request's path and query are signed in, so the sender and the receiver arrive at
/// the same text from what each of them holds.
/// </summary>
/// <remarks>
/// The sender holds the path as it will go on the wire. The receiver holds it as the server decoded
/// it, with <c>%3A</c> already a colon and only <c>%2F</c> left encoded. Each path segment is
/// therefore decoded and encoded again the one way <see cref="Uri.EscapeDataString(string)"/> does
/// it, which both starting points reach. Empty segments and a trailing slash are kept: they name
/// different routes. The query is signed as sent, since neither side decodes it. A path that
/// encodes a percent sign before two hex digits (<c>%2541</c>) decodes differently on the two
/// sides and is refused, so routes between servers do not use one.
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
}
