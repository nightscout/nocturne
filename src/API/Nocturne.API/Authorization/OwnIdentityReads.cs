using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Who reads the email address and the linked accounts of the person behind a request: the person in a session of their
/// own, and a credential given out for them only with <see cref="Scope.IdentityRead"/>.
/// </summary>
/// <remarks>
/// The scopes judged are the credential's own and not what the membership leaves of them, because the account is the
/// person's own and no site's.
/// </remarks>
public static class OwnIdentityReads
{
    /// <summary>Whether the request reads them.</summary>
    public static bool Allowed(HttpContext httpContext) =>
        httpContext.GetAuthContext() is { IsAuthenticated: true } auth
        && (SessionCredentials.IsSession(auth.AuthType)
            || auth.AuthType == AuthType.PlatformAccess
            || Allowed(auth.Scopes));

    /// <summary>Whether a credential with <paramref name="scopes"/> reads them.</summary>
    public static bool Allowed(IEnumerable<string> scopes) =>
        Scope.Satisfies(Scope.Normalize(scopes), Scope.IdentityRead);
}
