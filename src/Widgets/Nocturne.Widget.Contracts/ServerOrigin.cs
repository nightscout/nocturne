namespace Nocturne.Widget.Contracts;

/// <summary>Compares server URLs by scheme, host and port, which is what a token is bound to.</summary>
public static class ServerOrigin
{
    /// <summary>
    /// Whether both URLs name the same server. The case of the host, a default port written out, the path and a
    /// trailing slash make no difference. A URL that is not an absolute http or https one matches nothing.
    /// </summary>
    public static bool Same(string? first, string? second) =>
        Of(first) is { } origin && origin == Of(second);

    private static (string Scheme, string Host, int Port)? Of(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? (uri.Scheme, uri.IdnHost.ToLowerInvariant(), uri.Port)
            : null;
}
