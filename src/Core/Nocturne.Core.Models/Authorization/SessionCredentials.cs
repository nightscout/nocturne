namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// The credential types a session authenticates as, and which of them a session of an account is.
/// </summary>
/// <remarks>
/// A session token says who its subject is and nothing about what kind of account that is, so the
/// type is decided from the account's row each time the session authenticates
/// (<see cref="TypeFor"/>), not from a claim or from the path that issued it. A session minted by a
/// path that knows nothing of remote accounts is still a remote person's session.
/// <para>
/// <see cref="AuthType.RemoteSession"/> is the person at another server's browser, admitted here by
/// their home server. It is deliberately in none of the lists that say "the account holder signed
/// in": <c>RequireInteractiveSessionAttribute</c>, <see cref="MemberScopeResolver.UnscopedCredentialTypes"/>
/// and <see cref="PlatformAdminCredentials"/>. It is a session all the same: it ends with its
/// refresh-token family (<see cref="IsSession"/>).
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

    /// <summary>Whether <paramref name="authType"/> is a session, whoever's account it is for.</summary>
    public static bool IsSession(AuthType authType) => SessionTypes.Contains(authType);

    /// <summary>
    /// The type a session presented as <paramref name="presented"/> authenticates as for an account
    /// of <paramref name="kind"/>. Any other credential keeps its type.
    /// </summary>
    public static AuthType TypeFor(AuthType presented, SubjectKind kind) =>
        IsSession(presented) && !AccountOfThisServer.Is(kind) ? AuthType.RemoteSession : presented;
}
