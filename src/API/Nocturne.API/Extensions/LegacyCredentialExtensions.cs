namespace Nocturne.API.Extensions;

/// <summary>
/// Reads the credentials a Nightscout client sends outside the <c>Authorization</c> header.
/// </summary>
/// <seealso cref="AuthorizationHeaderExtensions"/>
public static class LegacyCredentialExtensions
{
    /// <summary>
    /// The API secret of the <c>api-secret</c> header, else of the <c>api_secret</c> header some older
    /// clients send, else of <c>?secret=</c>. Null or empty when none carries one.
    /// </summary>
    public static string? GetApiSecret(this HttpRequest request)
    {
        foreach (var header in (string[])["api-secret", "api_secret"])
        {
            if (request.Headers[header].FirstOrDefault() is { Length: > 0 } secret)
                return secret;
        }

        return request.Query["secret"].FirstOrDefault();
    }

    /// <summary>The access token of <c>?token=</c>. Null or empty when there is none.</summary>
    public static string? GetQueryToken(this HttpRequest request) => request.Query["token"].FirstOrDefault();

    /// <summary>
    /// Whether the caller sent a token or a secret that did not sign the request in. A cookie, the
    /// instance key and an <c>Authorization</c> scheme other than <c>Bearer</c>, which a reverse proxy
    /// may add, are not credentials of the caller here. A share host reads no credential, so it
    /// refuses none.
    /// </summary>
    public static bool HasRefusedCredential(this HttpContext context) =>
        !context.IsAuthenticated()
        && !context.IsShareAccess()
        && (!string.IsNullOrEmpty(context.Request.GetQueryToken())
            || !string.IsNullOrEmpty(context.Request.GetApiSecret())
            || !string.IsNullOrEmpty(context.Request.GetAuthorizationCredential()));
}
