namespace Nocturne.Core.Models;

/// <summary>Reads a web address a person or an app gave, to be opened or loaded by someone else's browser.</summary>
public static class HttpsUrl
{
    /// <summary>The URL when it is an absolute https URL with a host and no user information, else null.</summary>
    public static Uri? Parse(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps
        && url.Host.Length > 0
        && url.UserInfo.Length == 0
            ? url
            : null;
}
