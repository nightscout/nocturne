namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// The credential types a session authenticates as, and which of them is the account holder's own
/// sign-in.
/// </summary>
/// <remarks>
/// A session token says who its subject is and nothing about what kind of account that is, so the
/// type is decided from the account's row each time the session authenticates
/// (<see cref="TypeFor"/>), not from a claim or from the path that issued it. A session minted by a
/// path that knows nothing of remote accounts is still a remote person's session.
/// <para>
/// <see cref="AuthType.RemoteSession"/> is the person at another server's browser, admitted here by
/// their home server. It is deliberately not in <see cref="SignIn"/> or in
/// <see cref="PlatformAdminCredentials"/>. It is a session all the same: it ends with its
/// refresh-token family (<see cref="IsSession"/>).
/// </para>
/// <para>
/// <see cref="SignIn"/> is the person's own login: a session whose account is this server's. It
/// presents no scope of its own, so tenant membership is the only authority for it and a
/// <c>"*"</c> membership widens to superuser (<see cref="MemberScopeResolver.Resolve"/>). Every
/// other credential presents scopes that bound it (an OAuth token's consented scopes, a direct
/// grant's, an api-secret's, a guest link's) and is intersected with membership, so membership
/// never widens a scoped credential. A type absent from the set is treated as scoped: a new
/// credential type fails closed. The set is keyed on the type rather than on an empty scope list,
/// so a scoped credential granted no scopes is not read as unscoped. The same set decides which
/// requests <c>RequireInteractiveSessionAttribute</c> leaves open and which credential the
/// overview answers with every tenant of its subject (see <c>OverviewCredential</c>).
/// </para>
/// <para>
/// Why each type is in or out of <see cref="SignIn"/>. <see cref="AuthType.SessionCookie"/>:
/// <c>SessionCookieHandler</c> never sets <c>Scopes</c>, and the session JWT's permission claims
/// are the subject's global roles, unrelated to the tenant. <see cref="AuthType.LegacyJwt"/>:
/// <c>OAuthAccessTokenHandler</c> claims every JWT bearing a <c>scope</c> or <c>client_id</c>
/// claim, so one that reaches <c>SessionBearerHandler</c> has neither. <see cref="AuthType.Guest"/>,
/// <see cref="AuthType.InstanceKey"/> and <see cref="AuthType.PlatformAccess"/> are out because
/// <c>MemberScopeMiddleware</c> resolves them before it reaches membership. A direct grant row has
/// both a <c>TokenHash</c> and a <c>LegacySecretHash</c>, so one credential arrives as
/// <see cref="AuthType.DirectGrant"/> or <see cref="AuthType.ApiKey"/>; both stay scoped, or the
/// presentation format would pick the privilege level.
/// </para>
/// </remarks>
public static class SessionCredentials
{
    private static readonly IReadOnlySet<AuthType> SessionTypes = new HashSet<AuthType>
    {
        AuthType.SessionCookie,
        AuthType.LegacyJwt,
        AuthType.RemoteSession,
    };

    /// <summary>
    /// The account holder's own sign-in: a session cookie, or the same session token presented as a
    /// bearer. A session token reaches <c>SessionBearerHandler</c> only when it carries no scope or
    /// client claim, so it is the cookie's credential on another transport.
    /// </summary>
    public static readonly IReadOnlySet<AuthType> SignIn = new HashSet<AuthType>
    {
        AuthType.SessionCookie,
        AuthType.LegacyJwt,
    };

    /// <summary>Whether <paramref name="authType"/> is a session, whoever's account it is for.</summary>
    public static bool IsSession(AuthType authType) => SessionTypes.Contains(authType);

    /// <summary>
    /// The type a session presented as <paramref name="presented"/> authenticates as for an account
    /// of <paramref name="kind"/>. Any other credential keeps its type.
    /// </summary>
    public static AuthType TypeFor(AuthType presented, SubjectKind kind) =>
        IsSession(presented) && !AccountOfThisServer.Is(kind) ? AuthType.RemoteSession : presented;
}
