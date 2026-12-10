using System.Diagnostics.CodeAnalysis;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// A server's address in the one form it is stored, compared and signed in: <c>https://host</c>, or
/// <c>https://host:port</c> for a port other than 443. The host is lower-case and punycoded, with
/// no dot after it: <c>example.com.</c> is the same server as <c>example.com</c>, and the block list,
/// the self check and the pins all compare these strings.
/// </summary>
public static class PeerAddress
{
    public const int MaxLength = 255;

    /// <summary>
    /// False for anything that is not a bare https origin: another scheme, credentials, a path, a
    /// query or a fragment. A server's address names the whole server, so a URL that names
    /// something on it is refused, not trimmed.
    /// </summary>
    public static bool TryNormalize(string? value, [NotNullWhen(true)] out string? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0
            || uri.AbsolutePath != "/"
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || uri.IdnHost.Length == 0)
        {
            return false;
        }

        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost.ToLowerInvariant();
        if (host.EndsWith('.'))
            host = host[..^1];
        if (host.Length == 0 || host.EndsWith('.'))
            return false;

        var normalized = uri.IsDefaultPort ? $"https://{host}" : $"https://{host}:{uri.Port}";
        if (normalized.Length > MaxLength)
            return false;

        address = normalized;
        return true;
    }
}
