using System.Net;
using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.API.Authorization;
using Nocturne.API.Middleware;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Scope = Nocturne.Core.Models.Authorization.Scope;

namespace Nocturne.API.Extensions;

/// <summary>
/// The keys the auth pipeline parks its state under on <see cref="HttpContext.Items"/>.
/// </summary>
/// <remarks>
/// The bag is untyped and the keys were previously spelled out at every read site, so a typo read
/// as "absent" — which every consumer treats as unauthenticated or unscoped. Nothing outside
/// <see cref="HttpContextExtensions"/> should name them.
/// </remarks>
internal static class AuthContextKeys
{
    internal const string AuthContext = "AuthContext";
    internal const string LegacyAuthContext = "AuthenticationContext";
    internal const string GrantedScopes = "GrantedScopes";
    internal const string PermissionTrie = "PermissionTrie";
    internal const string TenantContext = "TenantContext";
    internal const string ShareAccess = "ShareAccess";
    internal const string WrappedPublicAccess = "WrappedPublicAccess";
    internal const string GrantCeiling = "GrantCeiling";
}

/// <summary>
/// Typed access to the auth state the middleware pipeline leaves on the request.
/// </summary>
/// <remarks>
/// Two different questions live here and they are NOT interchangeable:
/// <see cref="HasPermission"/> asks the legacy Nightscout <see cref="PermissionTrie"/>, which is
/// rebuilt from the resolved scopes and speaks the <c>api:entries:read</c> vocabulary;
/// <see cref="HasScope"/> asks the granted scope set directly in the <c>glucose.read</c>
/// vocabulary. A caller wanting a tenant permission atom wants <see cref="HasScope"/>.
/// </remarks>
public static class HttpContextExtensions
{
    /// <summary>
    /// The address to record for whoever made this request, as <see cref="GetClientIpAddress"/> gives it.
    /// </summary>
    public static string? GetClientAddress(this HttpContext context) =>
        context.GetClientIpAddress()?.ToString();

    /// <summary>
    /// What <see cref="ClientAddressMiddleware"/> stored for this request. A request that did not pass it
    /// is resolved here by the registered <see cref="ClientAddressResolver"/>, or reads the connection's
    /// address where none is registered. Never the unverified header.
    /// </summary>
    internal static IPAddress? GetClientIpAddress(this HttpContext context) =>
        context.Items.TryGetValue(ClientAddressItemKey, out var stored)
            ? stored as IPAddress
            : context.RequestServices?.GetService<ClientAddressResolver>() is { } resolver
                ? resolver.Resolve(context)
                : context.Connection.RemoteIpAddress;

    private const string ClientAddressItemKey = "ClientAddress";

    internal static void SetClientAddress(this HttpContext context, IPAddress? address) =>
        context.Items[ClientAddressItemKey] = address;

    /// <summary>
    /// Get the new-style authentication context from the request
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <returns>Authentication context or null if not set</returns>
    public static AuthContext? GetAuthContext(this HttpContext context)
    {
        return context.Items[AuthContextKeys.AuthContext] as AuthContext;
    }

    /// <summary>
    /// Get the legacy authentication context from the request (for backward compatibility)
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <returns>Legacy authentication context</returns>
    public static AuthenticationContext GetLegacyAuthContext(this HttpContext context)
    {
        return context.Items[AuthContextKeys.LegacyAuthContext] as AuthenticationContext
            ?? new AuthenticationContext();
    }

    /// <summary>
    /// Check if the current request has a specific permission
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <param name="permission">Permission to check</param>
    /// <returns>True if permission is granted</returns>
    public static bool HasPermission(this HttpContext context, string permission)
    {
        var permissionTrie = context.Items[AuthContextKeys.PermissionTrie] as PermissionTrie;
        if (permissionTrie == null)
        {
            return false;
        }

        return permissionTrie.Check(permission);
    }

    /// <summary>
    /// Check if the current request is authenticated
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <returns>True if authenticated</returns>
    public static bool IsAuthenticated(this HttpContext context)
    {
        return context.GetAuthContext()?.IsAuthenticated ?? false;
    }

    /// <summary>
    /// Get the subject ID for the current request
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <returns>Subject ID or null if not authenticated</returns>
    public static Guid? GetSubjectId(this HttpContext context)
    {
        return context.GetAuthContext()?.SubjectId;
    }

    /// <summary>
    /// Get the subject ID as a string for the current request (legacy compatibility)
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <returns>Subject ID as string or null if not authenticated</returns>
    public static string? GetSubjectIdString(this HttpContext context)
    {
        return context.GetAuthContext()?.SubjectId?.ToString();
    }

    /// <summary>
    /// The <c>oauth_grants</c> id the request's credential authenticates under, or null when the
    /// credential has no grant. <see cref="AuthContext.TokenId"/> means "the token row this
    /// credential came from", which is a grant id only for the grant-backed credential types; a
    /// platform-access or session cookie carries a JWT id instead, and a credential that carries
    /// no token id carries none.
    /// </summary>
    public static Guid? GetGrantId(this HttpContext context)
    {
        var authContext = context.GetAuthContext();
        if (authContext is null)
        {
            return null;
        }

        return authContext.AuthType is AuthType.OAuthAccessToken
            or AuthType.ApiKey
            or AuthType.DirectGrant
            or AuthType.Guest
            ? authContext.TokenId
            : null;
    }

    /// <summary>
    /// The SHA-1, in lower-case hex, of the API secret the request authenticated with, or null when
    /// another credential authenticated it.
    /// </summary>
    public static string? GetApiSecretHash(this HttpContext context) =>
        context.GetAuthContext() is { AuthType: AuthType.ApiKey, TokenId: not null }
            ? ApiKeyHandler.ReadSecretHash(context.Request)
            : null;

    /// <summary>
    /// Check if the current request holds superuser permissions
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <returns>True if the request holds superuser permissions</returns>
    public static bool IsSuperuser(this HttpContext context)
    {
        return context.HasPermission("*");
    }

    /// <summary>
    /// Get the resolved OAuth scopes for the current request.
    /// These are populated by the auth middleware from either OAuth token claims
    /// or translated from legacy Shiro-style permissions.
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <returns>Set of granted scope strings</returns>
    public static IReadOnlySet<string> GetGrantedScopes(this HttpContext context)
    {
        if (context.Items[AuthContextKeys.GrantedScopes] is IReadOnlySet<string> scopes)
        {
            return scopes;
        }

        return new HashSet<string>();
    }

    /// <summary>
    /// Check if the current request has a specific OAuth scope.
    /// Handles readwrite implying read, and * implying everything.
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <param name="scope">The scope to check</param>
    /// <returns>True if the scope is satisfied</returns>
    public static bool HasScope(this HttpContext context, string scope)
    {
        var grantedScopes = context.GetGrantedScopes();
        return Scope.Satisfies(grantedScopes, scope);
    }

    /// <summary>
    /// The authority this request acknowledges an excursion with, for
    /// <see cref="IAlertAcknowledgementService.AcknowledgeExcursionAsync"/>.
    /// </summary>
    public static AlertAcknowledgementAuthority GetAlertAcknowledgementAuthority(this HttpContext context) =>
        new(context.GetSubjectId(), context.GetGrantedScopes()) { GrantId = context.GetGrantId() };

    /// <summary>
    /// The refusal a history-clamped caller reads when an action would give someone more history
    /// than the caller can see.
    /// </summary>
    public const string HistoryCeilingDetail =
        "You can see the last 24 hours only, so you cannot give anyone more history than that.";

    /// <summary>
    /// Whether the caller may read only the last 24 hours, per
    /// <see cref="ICategoryReadContext.IsHistoryClamped"/>. A credential the caller mints for
    /// themselves inherits it (<see cref="InheritOwnCredentialHistoryClamp"/>); what they give anyone
    /// else is bounded by <see cref="CallerGrantCeiling"/> instead.
    /// </summary>
    public static bool IsCallerHistoryClamped(this HttpContext context) =>
        context.RequestServices?.GetService<ICategoryReadContext>()?.IsHistoryClamped == true;

    /// <summary>
    /// What the caller may give anyone else: the scopes, end and 24-hour limit of their direct reason
    /// on the request's tenant, the scopes resolved on the presenting credential as
    /// <see cref="GetGrantedScopes"/> resolves the sum. Null for a member who holds no direct reason in
    /// force, who gives nothing (<see cref="CallerAccessFromTeamProblem"/>).
    /// </summary>
    /// <remarks>
    /// A member's access is the sum of their reasons, and a team's reason is the team's and the site
    /// owner's to control. What a member gives someone else (a role, an invite, another member's
    /// access, a guest link, the public share, a credential for another subject) would outlive that
    /// reason and reach other people, so it is bounded by the direct reason alone: a caller whose
    /// direct reason is limited to the last 24 hours, or ends, gives nothing wider, even while a team
    /// reason widens their own reading. A credential the caller holds themselves stays bounded by the
    /// sum, since every request intersects it with the live membership. A caller held to no membership
    /// (the instance key, platform access, a guest, a non-member) gives from what the request
    /// resolved, as <see cref="GetGrantedScopes"/>, <see cref="CallerAccessEndsAt"/> and
    /// <see cref="IsCallerHistoryClamped"/> read it. <see cref="MemberScopeMiddleware"/> records it for
    /// a member.
    /// </remarks>
    public static GrantCeiling? CallerGrantCeiling(this HttpContext context) =>
        context.Items[AuthContextKeys.GrantCeiling] switch
        {
            GrantCeiling ceiling => ceiling,
            NoDirectReason => null,
            _ => new GrantCeiling(context.GetGrantedScopes(), context.CallerAccessEndsAt(), context.IsCallerHistoryClamped()),
        };

    /// <summary>Records what the member the request resolved may give: <see cref="CallerGrantCeiling"/>.</summary>
    internal static void SetGrantCeiling(this HttpContext context, GrantCeiling? ceiling) =>
        context.Items[AuthContextKeys.GrantCeiling] = ceiling ?? (object)NoDirectReason.Instance;

    private sealed class NoDirectReason
    {
        public static readonly NoDirectReason Instance = new();
    }

    /// <summary>
    /// The 503 a read answers when the tenant's settings could not be read. The condition is transient, so
    /// the caller is worth retrying.
    /// </summary>
    public static ObjectResult SettingsUnavailableProblem(this ControllerBase controller, string detail) =>
        controller.Problem(
            detail: detail,
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Settings Unavailable");

    /// <summary>
    /// The 409 for a caller who holds no direct reason (<see cref="CallerGrantCeiling"/>), returned
    /// before anything is written.
    /// </summary>
    public static ObjectResult CallerAccessFromTeamProblem(this ControllerBase controller) =>
        controller.ProblemWithCode(CallerAccessFromTeam.Code, CallerAccessFromTeam.Detail, StatusCodes.Status409Conflict);

    /// <summary>
    /// The 403 for a device credential's mint or keep whose maker, keeper or presented credential lost the
    /// access the request read before the write was stored (<see cref="MemberAccessChangedException"/>); nothing
    /// was stored.
    /// </summary>
    public static ObjectResult CallerAccessChangedProblem(this ControllerBase controller) =>
        controller.Problem(detail: CallerAccessChangedDetail, statusCode: StatusCodes.Status403Forbidden, title: "Forbidden");

    /// <summary>The refusal <see cref="CallerAccessChangedProblem"/> reads.</summary>
    public const string CallerAccessChangedDetail = "Your access to this site changed, so nothing was saved.";

    /// <summary>
    /// Clamps every read on the request's services to the last 24 hours, through
    /// <see cref="ICategoryReadContext"/>, which every context of the request and the PHI caches
    /// read. There is no way to lift it.
    /// </summary>
    public static void ClampMemberHistory(this HttpContext context) =>
        context.RequestServices.GetService<ICategoryReadContext>()?.ClampMemberHistory();

    /// <summary>
    /// The history limit a credential the caller mints for themselves carries: the requested limit,
    /// or the caller's own (<see cref="IsCallerHistoryClamped"/>).
    /// </summary>
    public static bool InheritOwnCredentialHistoryClamp(this HttpContext context, bool requested) =>
        requested || context.IsCallerHistoryClamped();

    /// <summary>
    /// The history limit what the caller gives someone else carries: the requested limit, or the
    /// limit of what the caller may give (<see cref="CallerGrantCeiling"/>).
    /// </summary>
    public static bool InheritGivenHistoryClamp(this HttpContext context, bool requested) =>
        requested || context.CallerGrantCeiling() is not { HistoryClamped: false };

    /// <summary>
    /// The refusal a caller whose own access ends on a date reads when an action would give someone
    /// access that lasts longer.
    /// </summary>
    public const string AccessEndCeilingDetail =
        "Your access ends on a date, so you cannot give anyone access that lasts longer than yours.";

    /// <summary>
    /// The refusal a caller whose own access ends on a date reads on any change to public sharing,
    /// in either direction: a public link carries no end date, so it could outlast the caller.
    /// </summary>
    public const string PublicSharingEndDateDetail =
        "Your access ends on a date, so you cannot change public sharing.";

    /// <summary>
    /// The refusal of a change to public sharing by a caller whose access to give ends (403) or who
    /// holds no direct reason (409, <see cref="CallerGrantCeiling"/>), or null when the caller may go
    /// on. Checked before anything is written or evicted, so a refusal changes nothing.
    /// </summary>
    public static ObjectResult? PublicSharingEndDateRefusal(this ControllerBase controller) =>
        controller.HttpContext.CallerGrantCeiling() switch
        {
            null => controller.CallerAccessFromTeamProblem(),
            { AccessEndsAt: null } => null,
            _ => controller.Problem(detail: PublicSharingEndDateDetail, statusCode: StatusCodes.Status403Forbidden),
        };

    /// <summary>
    /// The refusal of an action that hands out or widens the public link and gives <paramref name="categories"/> with
    /// it, or null when the caller may go on. A caller can only share the categories they can read, and one limited to
    /// the last 24 hours cannot give <paramref name="fullHistory"/>. A member's own access counts, not what a team
    /// gives them (<see cref="CallerGrantCeiling"/>).
    /// </summary>
    public static ObjectResult? SharingRefusal(
        this ControllerBase controller, IEnumerable<string> categories, bool fullHistory)
    {
        var ceiling = controller.HttpContext.CallerGrantCeiling() ?? GrantCeiling.Nothing;
        if (Scope.ValidateDelegation(categories, ceiling.Scopes) is { } violation)
            return controller.Problem(detail: violation.Description, statusCode: StatusCodes.Status403Forbidden, title: violation.Code);

        return fullHistory && ceiling.HistoryClamped
            ? controller.Problem(detail: HistoryCeilingDetail, statusCode: StatusCodes.Status403Forbidden)
            : null;
    }

    /// <summary>
    /// Whether the request read the caller as a member of its tenant: the membership
    /// <see cref="CallerAccessEndsAt"/> reads. False for a credential held to no membership.
    /// </summary>
    public static bool IsCallerMember(this HttpContext context) =>
        context.GetAuthContext() is { SubjectId: { } subjectId, TenantId: { } tenantId }
        && RequestMembership.Of(context, subjectId, tenantId)?.Membership is not null;

    /// <summary>
    /// When the caller's own membership of the request's tenant ends, read from the membership the
    /// request authenticated with; null when it does not end or the credential is held to no
    /// membership (the instance key, platform access). What the caller makes lives as long as this
    /// (<see cref="CredentialMakerAsync"/>); what they give anyone else is bounded by
    /// <see cref="CallerGrantCeiling"/> instead.
    /// </summary>
    public static DateTime? CallerAccessEndsAt(this HttpContext context) =>
        context.GetAuthContext() is { SubjectId: { } subjectId, TenantId: { } tenantId }
            ? RequestMembership.Of(context, subjectId, tenantId)?.Membership?.Access.AccessEndsAt
            : null;

    /// <summary>
    /// Whether the caller may not mint a credential: its subject was read as inactive when the request
    /// authenticated, or it is a session caller whose session has ended
    /// (<see cref="CallerSessionLiveness"/>). A session or OAuth access token outlives its subject's
    /// deactivation, and a session access token outlives its session, by up to its lifetime, so an
    /// action that mints a credential refuses that caller here and answers it with
    /// <see cref="ControllerBase.Challenge()"/>, as it answers an anonymous caller, or as the action
    /// answers a refused request where it has such an answer.
    /// </summary>
    public static async Task<bool> IsCallerInactiveAsync(this HttpContext context, CancellationToken ct) =>
        context.GetAuthContext() is { SubjectId: { } subjectId, TenantId: { } tenantId } auth
        && (RequestMembership.Of(context, subjectId, tenantId) is { SubjectIsInactive: true }
            || await HasSessionEndedAsync(context, auth, ct));

    /// <summary>
    /// <see cref="IsCallerInactiveAsync"/> for a route served without a resolved tenant, where the
    /// request carries no membership to read it from: the subject's own row is read instead
    /// (<see cref="ISubjectRepository.GetSignInStateAsync"/>), and the refusal is answered the same way.
    /// A subject with no row counts as inactive.
    /// </summary>
    public static async Task<bool> IsCallerSubjectInactiveAsync(this HttpContext context, CancellationToken ct) =>
        context.GetAuthContext() is { SubjectId: { } subjectId } auth
        && (await context.RequestServices.GetRequiredService<ISubjectRepository>()
                .GetSignInStateAsync(subjectId, ct) is not { IsActive: true }
            || await HasSessionEndedAsync(context, auth, ct));

    /// <summary>
    /// Whether the caller signed in with a session that an action minting a credential would refuse:
    /// <see cref="IsCallerInactiveAsync"/> when the request resolved a tenant, otherwise
    /// <see cref="IsCallerSubjectInactiveAsync"/>. Every other credential answers false.
    /// </summary>
    public static async Task<bool> IsSessionCallerInactiveAsync(this HttpContext context, CancellationToken ct) =>
        context.GetAuthContext() is { } auth
        && CallerSessionLiveness.IsSessionCaller(auth)
        && (auth.TenantId is not null
            ? await context.IsCallerInactiveAsync(ct)
            : await context.IsCallerSubjectInactiveAsync(ct));

    private static async Task<bool> HasSessionEndedAsync(HttpContext context, AuthContext auth, CancellationToken ct) =>
        CallerSessionLiveness.IsSessionCaller(auth)
        && await context.RequestServices.GetRequiredService<CallerSessionLiveness>().HasEndedAsync(auth, ct);

    /// <summary>
    /// The maker a device credential this caller creates is stamped with, or null when no subject is
    /// authenticated. Its end is the earlier of the caller's own access end
    /// (<see cref="CallerAccessEndsAt"/>) and the expiry of the grant the request presented, so a
    /// credential cannot make one that outlasts itself. A presented grant that a member made for
    /// another subject, a device credential, passes its maker on, so the member stays the one whose
    /// end date and removal reach what it makes.
    /// </summary>
    /// <remarks>
    /// The request read only the caller's membership (<see cref="IsCallerMember"/>), so a maker passed on
    /// is read as a member by one read of their membership here. A stamp alone does not say: a platform
    /// caller's credentials carry one, and so do those a member with no end date left behind when removed.
    /// The presented grant is read again after that membership read and its end taken from the second read.
    /// A removal that commits before the membership read has stamped its cap on the grant if the maker's
    /// access had an end, and left it live if it had none, as a removal leaves every credential of such a
    /// maker; one that commits after it is refused under the maker's lock.
    /// </remarks>
    /// <exception cref="MemberAccessChangedException">
    /// The presented grant was revoked, deleted or stopped at the read after the maker's membership read, so
    /// nothing it makes may be stored.
    /// </exception>
    public static async Task<CredentialMaker?> CredentialMakerAsync(this HttpContext context, CancellationToken ct)
    {
        if (context.GetAuthContext() is not { SubjectId: { } subjectId } auth)
            return null;

        var accessEndsAt = context.CallerAccessEndsAt();
        if (auth is not { TokenId: { } grantId, TenantId: { } tenantId })
            return new CredentialMaker(subjectId, accessEndsAt, context.IsCallerMember());

        var grants = context.RequestServices.GetRequiredService<IOAuthGrantRepository>();
        if (await grants.GetStateAsync(tenantId, grantId, ct) is not { } firstRead)
            return new CredentialMaker(subjectId, accessEndsAt, context.IsCallerMember());

        var presented = (OAuthGrantState?)firstRead;
        var maker = subjectId;
        var readAsMember = context.IsCallerMember();
        if (firstRead.CreatedBySubjectId is { } madeBy && madeBy != subjectId)
        {
            maker = madeBy;
            readAsMember = await context.RequestServices.GetRequiredService<ITenantMemberService>().IsMemberAsync(madeBy, tenantId, ct);
            presented = await grants.GetStateAsync(tenantId, grantId, ct);
        }

        return presented is { } live && live.IsLiveAt(context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime)
            ? new CredentialMaker(maker, TimeBounds.Earlier(accessEndsAt, live.ExpiresAt), readAsMember)
            : throw new MemberAccessChangedException();
    }

    /// <summary>
    /// Which Nightscout API tokens a list may show this caller, or null when it may show none: the
    /// tokens the caller could create. A caller the create refuses (<see cref="DenyDemoSubjectAttribute"/>, <see cref="IsCallerInactiveAsync"/>,
    /// <see cref="CredentialMakerAsync"/>) is shown none.
    /// </summary>
    public static async Task<SubjectTokenCeiling?> SubjectTokenCeilingAsync(this HttpContext context, CancellationToken ct)
    {
        if (await DenyDemoSubjectAttribute.RefusesAsync(context) || await context.IsCallerInactiveAsync(ct))
        {
            return null;
        }

        try
        {
            return new SubjectTokenCeiling((await context.CredentialMakerAsync(ct))?.AccessEndsAt, context.IsCallerHistoryClamped());
        }
        catch (MemberAccessChangedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the caller may remove the expiry of a device credential, so it outlasts the member who
    /// set it up: an interactive session (<see cref="RequireInteractiveSessionAttribute"/>) of a caller
    /// who may give the managing of members and whose access to give does not end
    /// (<see cref="CallerGrantCeiling"/>). The keep endpoint and the connections list's <c>CanKeep</c>
    /// both read this.
    /// </summary>
    public static bool MayKeepDeviceCredentials(this HttpContext context) =>
        !RequireInteractiveSessionAttribute.Refuses(context)
        && context.CallerGrantCeiling() is { AccessEndsAt: null } ceiling
        && Scope.Satisfies(ceiling.Scopes, Scope.MembersManage);

    /// <summary>
    /// Whether the caller sees and revokes the tokens of the site's device subject. Not every member who can
    /// read the site's data does. The token list, its revoke and the connections list all read this.
    /// </summary>
    /// <remarks>
    /// The tokens belong to nobody (see <see cref="ISubjectRepository.FindDeviceSubjectAsync"/>), so no
    /// person's own list contains them, and somebody has to be able to stop the token of a lost phone.
    /// </remarks>
    public static bool ManagesSiteTokens(this HttpContext context) => context.HasScope(Scope.MembersManage);

    /// <summary>
    /// The refusal a caller whose own access ends reads when they try to keep a device credential.
    /// </summary>
    public const string KeepDeviceCredentialEndDateDetail =
        "Your access ends on a date, so you cannot keep a connection after the date it stops.";

    /// <summary>The end a membership this caller creates carries: the requested one, or the end of what the caller may give (<see cref="CallerGrantCeiling"/>).</summary>
    public static DateTime? InheritAccessEnd(this HttpContext context, DateTime? requested) =>
        requested ?? context.CallerGrantCeiling()?.AccessEndsAt;

    /// <summary>
    /// Whether <paramref name="requested"/> would outlast the caller's access to give
    /// (<see cref="CallerGrantCeiling"/>): later than its end, or no end at all, for a caller whose
    /// access to give ends; always, for a caller who gives nothing.
    /// </summary>
    public static bool OutlastsCallerAccess(this HttpContext context, DateTime? requested) =>
        context.CallerGrantCeiling() is not { } ceiling || MembershipLiveness.Outlasts(ceiling.AccessEndsAt, requested);

    /// <summary>The refusal a caller whose access ends reads on a member whose access outlasts the caller's.</summary>
    public const string MemberOutlastsCallerDetail = "This member's access lasts longer than yours.";

    /// <summary>The refusal of a change to the whole access of a member who holds a permission the caller could not grant.</summary>
    public const string MemberHoldsMoreDetail =
        "This member has a permission that you cannot give, so you cannot remove, pause or resume them, or change their end date or 24-hour limit.";

    /// <summary>The refusal of any change to the access of a member with full history by a caller who can give only the last 24 hours.</summary>
    public const string MemberReadsMoreHistoryDetail =
        "This member can see more history than you can give, so you cannot change, pause or resume their access, or remove them.";

    /// <summary>The refusal of taking a permission the caller could not grant from a member or a role.</summary>
    public const string UngrantablePermissionRemovalDetail = "Cannot remove a permission you cannot grant.";

    /// <summary>The refusal of deleting a role that holds a permission the caller could not grant.</summary>
    public const string RoleHoldsMoreDetail =
        "This role has a permission that you cannot give, so you cannot delete it.";

    /// <summary>The refusal a caller whose access ends reads on an invite that would give access that outlasts the caller's.</summary>
    public const string InviteOutlastsCallerDetail = "This invite gives access that lasts longer than yours.";

    /// <summary>The refusal a caller whose access ends reads on a role held by a member whose access outlasts the caller's.</summary>
    public const string RoleHeldPastCallerDetail = "A member whose access lasts longer than yours has this role.";

    /// <summary>The refusal a caller whose access ends reads on a role a live invite gives, where the invite's access outlasts the caller's.</summary>
    public const string RoleInvitedPastCallerDetail = "An invite that gives access longer than yours uses this role.";

    /// <summary>The refusal a caller who can give only the last 24 hours reads on a role a member with full history holds.</summary>
    public const string RoleHeldWithFullHistoryDetail = "A member who can see more history than you can give has this role.";

    /// <summary>The refusal a caller who can give only the last 24 hours reads on a role a live invite gives with full history.</summary>
    public const string RoleInvitedWithFullHistoryDetail = "An invite that gives more history than you can give uses this role.";

    /// <summary>
    /// The 403 for a change to a member whose access ends at <paramref name="memberEnd"/>, or null
    /// when the caller may go on (<see cref="OutlastsCallerAccess"/>). Checked before anything is
    /// written or evicted, so a refusal changes nothing.
    /// </summary>
    public static ObjectResult? MemberOutlastsCallerRefusal(this ControllerBase controller, DateTime? memberEnd) =>
        controller.HttpContext.OutlastsCallerAccess(memberEnd)
            ? controller.Problem(detail: MemberOutlastsCallerDetail, statusCode: StatusCodes.Status403Forbidden)
            : null;

    private const string ReaderItemKey = "TenantReader";

    /// <summary>
    /// Records who the request reads as, once authentication and member scope have narrowed it.
    /// Kept in <see cref="HttpContext.Items"/> because SignalR serves a long-polling connection from a
    /// copy of the upgrade request: the copy keeps the items but gets a DI scope of its own that never
    /// ran the middleware.
    /// </summary>
    public static void RecordReader(this HttpContext context) =>
        context.Items[ReaderItemKey] = TenantReader.Of(context.RequestServices);

    /// <summary>The reader <see cref="RecordReader"/> recorded, or null when the request recorded none.</summary>
    public static TenantReader? GetRecordedReader(this HttpContext context) =>
        context.Items.TryGetValue(ReaderItemKey, out var reader) ? reader as TenantReader : null;

    /// <summary>
    /// The tenant the request resolved to, or <see langword="null"/> when it resolved to none.
    /// </summary>
    public static TenantContext? GetTenantContext(this HttpContext context)
    {
        return context.Items[AuthContextKeys.TenantContext] as TenantContext;
    }

    /// <summary>Records the resolved tenant for the rest of the pipeline.</summary>
    public static void SetTenantContext(this HttpContext context, TenantContext tenantContext)
    {
        context.Items[AuthContextKeys.TenantContext] = tenantContext;
    }

    /// <summary>
    /// The legacy permission trie the request resolved to, or <see langword="null"/> when the
    /// credential produced none.
    /// </summary>
    /// <seealso cref="HasPermission"/>
    public static PermissionTrie? GetPermissionTrie(this HttpContext context)
    {
        return context.Items[AuthContextKeys.PermissionTrie] as PermissionTrie;
    }

    /// <summary>Records the resolved permission trie.</summary>
    public static void SetPermissionTrie(this HttpContext context, PermissionTrie trie)
    {
        context.Items[AuthContextKeys.PermissionTrie] = trie;
    }

    /// <summary>Records the resolved granted scopes.</summary>
    public static void SetGrantedScopes(this HttpContext context, IReadOnlySet<string> scopes)
    {
        context.Items[AuthContextKeys.GrantedScopes] = scopes;
    }

    /// <summary>
    /// Records the legacy authentication context v1-v3 read through
    /// <see cref="GetLegacyAuthContext"/>. Written from the same place as the modern one, so the
    /// pair cannot fall out of step.
    /// </summary>
    public static void SetLegacyAuthContext(
        this HttpContext context, AuthenticationContext legacyContext)
    {
        context.Items[AuthContextKeys.LegacyAuthContext] = legacyContext;
    }

    /// <summary>Records the resolved auth context.</summary>
    public static void SetAuthContext(this HttpContext context, AuthContext authContext)
    {
        context.Items[AuthContextKeys.AuthContext] = authContext;
    }

    /// <summary>
    /// Whether the request arrived on a public share link (<c>{token}.share.{domain}</c>), which is
    /// anonymous and category-narrowed rather than a signed-in session.
    /// </summary>
    public static bool IsShareAccess(this HttpContext context)
    {
        return context.Items[AuthContextKeys.ShareAccess] is true;
    }

    /// <summary>Marks the request as arriving on a public share link.</summary>
    public static void SetShareAccess(this HttpContext context)
    {
        context.Items[AuthContextKeys.ShareAccess] = true;
    }

    /// <summary>
    /// Whether the request arrived on the public year-in-review host (<c>wrapped.{domain}</c>), which carries no
    /// tenant, no share and no caller. Only its public endpoints answer it.
    /// </summary>
    public static bool IsWrappedPublicAccess(this HttpContext context) =>
        context.Items[AuthContextKeys.WrappedPublicAccess] is true;

    /// <summary>Marks the request as arriving on the public year-in-review host.</summary>
    public static void SetWrappedPublicAccess(this HttpContext context) =>
        context.Items[AuthContextKeys.WrappedPublicAccess] = true;
}
