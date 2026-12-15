namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// Resolves what a tenant membership grants on a given credential: the single place that turns a
/// member's effective permissions (role permissions ∪ direct permissions) into the granted scope
/// set. <c>MemberScopeMiddleware</c> applies it per request; <c>TenantOverviewService</c> applies it
/// per membership to decide which tenants the caller may see. Both must agree, or the tenant picker
/// and the endpoints it links to disagree about access.
/// </summary>
/// <seealso cref="Scope"/>
/// <seealso cref="Scope"/>
/// <seealso cref="ScopeTranslator"/>
public static class MemberScopeResolver
{
    /// <summary>
    /// Credential types that carry no scope grant of their own — the authenticated human's own
    /// interactive login. Tenant membership is the only authority for these, so a <c>"*"</c>
    /// membership widens to superuser. Every other credential presents scopes that bound what it
    /// may do (an OAuth access token's consented scopes, a direct grant's scopes, an API key's
    /// grant scopes, a guest link's scopes) and is intersected with membership instead. Membership
    /// resolution must never widen a scoped credential, or the consent decision is erased. Keyed on
    /// the credential type rather than on "the scope list is empty", so a scoped credential granted
    /// no scopes is not read as unscoped. Types absent from this set are treated as scoped (fail
    /// closed).
    /// </summary>
    /// <remarks>
    /// Per-type basis for membership:
    /// <list type="bullet">
    /// <item><see cref="AuthType.SessionCookie"/> — <c>SessionCookieHandler</c> never sets
    /// <c>Scopes</c>; the session JWT's permission claims are the subject's global
    /// <c>SubjectRoles</c>, which are unrelated to this tenant.</item>
    /// <item><see cref="AuthType.LegacyJwt"/> — structurally unscoped:
    /// <c>OAuthAccessTokenHandler</c> runs first and claims every JWT bearing a <c>scope</c> or
    /// <c>client_id</c> claim, so a JWT that reaches <c>SessionBearerHandler</c> has neither.
    /// <c>SessionService</c> mints session tokens through the same <c>IJwtService</c>, so this is
    /// the same credential as a session cookie presented on a different transport.</item>
    /// </list>
    /// <see cref="AuthType.Guest"/>, <see cref="AuthType.InstanceKey"/> and
    /// <see cref="AuthType.PlatformAccess"/> are absent because <c>MemberScopeMiddleware</c>
    /// resolves them before reaching membership at all; <see cref="AuthType.OAuthAccessToken"/>,
    /// <see cref="AuthType.DirectGrant"/> and <see cref="AuthType.ApiKey"/> are absent because
    /// their scopes are a consent boundary. A direct grant row carries both a <c>TokenHash</c>
    /// (<c>Authorization: Bearer</c> / <c>?token=</c>) and a <c>LegacySecretHash</c> (the SHA-1
    /// api-secret header), so one credential arrives as either <see cref="AuthType.DirectGrant"/>
    /// or <see cref="AuthType.ApiKey"/>; both must resolve here, or the presentation format picks
    /// the privilege level. <see cref="AuthType.RemoteSession"/> is absent because its account is
    /// another server's: its membership counts only as <see cref="CountedPermissions"/> says.
    /// </remarks>
    public static readonly IReadOnlySet<AuthType> UnscopedCredentialTypes = new HashSet<AuthType>
    {
        AuthType.SessionCookie,
        AuthType.LegacyJwt,
    };

    /// <summary>
    /// What a membership's effective permissions count as on <paramref name="authType"/>: a remote
    /// person's session (<see cref="AuthType.RemoteSession"/>) is a remote account's, and counts as
    /// <see cref="MemberPermissions.CountedFor"/> says; every other credential takes them as read,
    /// which <see cref="MemberPermissions.Effective"/> has already counted for the account's kind.
    /// </summary>
    public static IReadOnlySet<string> CountedPermissions(IReadOnlySet<string> effectivePermissions, AuthType authType) =>
        authType == AuthType.RemoteSession
            ? MemberPermissions.CountedFor(effectivePermissions, SubjectKind.Remote).ToHashSet(StringComparer.Ordinal)
            : effectivePermissions;

    /// <summary>
    /// Whether a membership is exempt from its own <c>limit_to_24_hours</c> flag: an owner or a
    /// <see cref="Scope.TenantSettings"/> holder runs the tenant, and clamping them would hide the
    /// record they administer. The member editors refuse to set the flag on such a member and
    /// <c>MemberScopeMiddleware</c> ignores it if a row holds it anyway. A credential's own limit
    /// still applies, since that is a ceiling the holder chose for the token.
    /// </summary>
    /// <param name="effectivePermissions">Role permissions unioned with direct permissions.</param>
    public static bool IsExemptFromHistoryClamp(IEnumerable<string> effectivePermissions) =>
        Scope.Satisfies(Scope.NormalizeMemberPermissions(effectivePermissions), Scope.TenantSettings);

    /// <summary>
    /// Whether a credential presented on a membership may read only the last 24 hours. The narrower
    /// of the two limits wins: a credential may carry its own (a direct grant issued for a
    /// follower's phone), and the membership must not widen a token that was deliberately
    /// restricted. The membership's own flag is ignored for a member
    /// <see cref="IsExemptFromHistoryClamp"/> exempts.
    /// </summary>
    /// <param name="credentialLimitTo24Hours">The credential's own limit.</param>
    /// <param name="membershipLimitTo24Hours">The membership's <c>limit_to_24_hours</c> flag.</param>
    /// <param name="effectivePermissions">Role permissions unioned with direct permissions.</param>
    public static bool IsHistoryClamped(
        bool credentialLimitTo24Hours,
        bool membershipLimitTo24Hours,
        IEnumerable<string> effectivePermissions) =>
        credentialLimitTo24Hours
        || (membershipLimitTo24Hours && !IsExemptFromHistoryClamp(effectivePermissions));

    /// <summary>
    /// <see cref="IsHistoryClamped(bool, bool, IEnumerable{string})"/> for a membership presented on
    /// <paramref name="authType"/>, whose permissions count as <see cref="CountedPermissions"/> says.
    /// </summary>
    public static bool IsHistoryClamped(
        bool credentialLimitTo24Hours,
        bool membershipLimitTo24Hours,
        IReadOnlySet<string> effectivePermissions,
        AuthType authType) =>
        IsHistoryClamped(
            credentialLimitTo24Hours, membershipLimitTo24Hours, CountedPermissions(effectivePermissions, authType));

    /// <summary>
    /// The refusal a member editor reads when asked to clamp a member
    /// <see cref="IsExemptFromHistoryClamp"/> exempts.
    /// </summary>
    public const string ExemptFromHistoryClampDetail =
        "An owner or a member who manages site settings cannot be limited to the last 24 hours.";

    /// <summary>
    /// The scopes a membership grants its member with no credential of their own to bound it: what the
    /// member may act on or give on their own behalf. <paramref name="effectivePermissions"/> must have
    /// been counted for the member's account (<see cref="MemberPermissions.Effective"/>), as every
    /// membership read is, so a remote account's resolves to no permission that runs the site.
    /// </summary>
    public static IReadOnlySet<string> ResolveForMember(IReadOnlySet<string> effectivePermissions) =>
        Resolve(effectivePermissions, AuthType.SessionCookie, new HashSet<string>());

    /// <summary>
    /// Whether an acknowledgement by someone holding <paramref name="effectivePermissions"/> applies to everyone
    /// the alert reaches, rather than muting it for them alone: the membership grants
    /// <see cref="Scope.AlertsReadWrite"/> (<see cref="ResolveForMember"/>).
    /// </summary>
    public static bool AcknowledgesForEveryone(IReadOnlySet<string> effectivePermissions) =>
        Scope.Satisfies(ResolveForMember(effectivePermissions), Scope.AlertsReadWrite);

    /// <summary>
    /// Resolves the scopes a membership grants on a credential.
    /// </summary>
    /// <param name="effectivePermissions">
    /// The membership's effective permissions: role permissions unioned with direct permissions.
    /// These come from the tenant RBAC vocabulary, so they are normalized through
    /// <see cref="Scope.NormalizeMemberPermissions"/> rather than
    /// <see cref="Scope.Normalize(IEnumerable{string})"/>.
    /// </param>
    /// <param name="authType">The credential type, matched against <see cref="UnscopedCredentialTypes"/>.</param>
    /// <param name="credentialScopes">
    /// The scopes the credential presents. Ignored for an unscoped credential, which has none, and
    /// for a remote person's session, which has none either and is bounded by
    /// <see cref="CountedPermissions"/> instead.
    /// </param>
    /// <returns>The granted scope set. Empty when the membership grants nothing.</returns>
    public static IReadOnlySet<string> Resolve(
        IReadOnlySet<string> effectivePermissions,
        AuthType authType,
        IReadOnlySet<string> credentialScopes)
    {
        var isUnscoped = UnscopedCredentialTypes.Contains(authType);
        if (authType == AuthType.RemoteSession)
        {
            // Its token carries nothing of its own, so the counted membership is the whole ceiling.
            effectivePermissions = CountedPermissions(effectivePermissions, authType);
            isUnscoped = true;
        }

        // Superuser on an unscoped credential: membership is the whole authority. The raw
        // permissions are published (rather than the normalized expansion) so "*" itself reaches
        // RequireScope checks and ScopeTranslator collapses the trie to a wildcard.
        if (isUnscoped && effectivePermissions.Contains(Scope.FullAccess))
            return effectivePermissions;

        var memberScopes = Scope.NormalizeMemberPermissions(effectivePermissions).ToHashSet();

        // Member-personal device scopes are not part of the role intersection. device.notify /
        // device.actuate authorize the alert engine to drive the member's OWN registered client
        // devices (rows RLS-scoped to the member's subject), not patient data. Role rows are
        // persisted per tenant at seed time and never reconciled
        // (TenantRoleService.SeedRolesForTenantAsync skips existing slugs), so roles seeded before
        // these atoms existed would strip the scopes for every pre-existing tenant — no relink or
        // re-consent can fix that. Treat them as held by any member with at least one permission;
        // zero-permission members (the Denied seed role) stay fully stripped because alert
        // actuations reveal patient state. Added before the intersection below, so a scoped
        // credential still has to carry them.
        if (effectivePermissions.Count > 0)
            memberScopes.UnionWith(Scope.MemberPersonalScopes);

        // No grant to intersect against, so membership is the whole ceiling. An empty scope list on
        // an unscoped credential is the absence of a ceiling, not a ceiling of nothing: intersecting
        // against it resolved every non-owner member — Admin, Clinician, Caretaker, Viewer — to zero
        // scopes, because only an Owner escaped through the superuser branch above.
        if (isUnscoped)
            return memberScopes;

        // Scoped credential: the grant is a consent boundary that membership must not widen past.
        //
        // The credential's scopes are re-normalized through the REQUEST vocabulary, which drops
        // anything a client could not have asked for — in particular the tenant-administration
        // atoms, which are absent from ValidRequestScopes precisely because no client may request
        // them and no user may consent to them. Without this the intersection would honour an
        // administration atom that reached a credential's scope list by any route (a hand-written
        // grant row, a future endpoint), because an exact match satisfies the intersection. Making
        // it structural here means the property does not rest on every issuing path staying correct.
        var boundedCredentialScopes = Scope.Normalize(credentialScopes);

        var resolved = new HashSet<string>();
        foreach (var memberScope in memberScopes)
        {
            if (Scope.Satisfies(boundedCredentialScopes, memberScope))
            {
                resolved.Add(memberScope);
                continue;
            }

            // A membership atom on a narrower credential downgrades to what both permit instead of
            // dropping: glucose.readwrite on a glucose.read token resolves to glucose.read, and
            // alerts.readwrite on an alerts.acknowledge token to alerts.acknowledge.
            // NormalizeMemberPermissions does not add the narrower atoms, so without this the
            // member resolved to neither.
            resolved.UnionWith(Scope.NarrowerScopes(memberScope)
                .Where(narrower => Scope.Satisfies(boundedCredentialScopes, narrower)));
        }

        return resolved;
    }
}
