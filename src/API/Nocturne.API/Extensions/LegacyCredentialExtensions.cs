using Nocturne.API.Middleware.Handlers;

namespace Nocturne.API.Extensions;

/// <summary>
/// Reads the credentials a Nightscout client sends outside the <c>Authorization</c> header.
/// </summary>
/// <seealso cref="AuthorizationHeaderExtensions"/>
public static class LegacyCredentialExtensions
{
    /// <summary>The access token of <c>?token=</c>. Null or empty when there is none.</summary>
    public static string? GetQueryToken(this HttpRequest request) => request.Query["token"].FirstOrDefault();

    /// <summary>
    /// Whether the caller sent a token or a secret, or the place of one with nothing in it, and the request
    /// is not signed in. LoopFollow asks with an empty token when it has none, and offers to make one only
    /// when that is refused. A cookie, the instance key and an <c>Authorization</c> scheme other than
    /// <c>Bearer</c>, which a reverse proxy may add, are not credentials of the caller here. A share host
    /// reads no credential, so it refuses none.
    /// </summary>
    public static bool HasRefusedCredential(this HttpContext context) =>
        !context.IsAuthenticated()
        && !context.IsShareAccess()
        && (context.Request.Query.ContainsKey("token")
            || ApiKeyHandler.NamesSecret(context.Request)
            || NamesBearer(context.Request));

    /// <remarks>The server cuts the space at the end of a header, so an empty <c>Bearer</c> arrives as the word alone.</remarks>
    private static bool NamesBearer(HttpRequest request) =>
        request.GetAuthorizationCredential() is not null
        || string.Equals(request.Headers.Authorization.FirstOrDefault(), "Bearer", StringComparison.OrdinalIgnoreCase);
}
