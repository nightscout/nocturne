using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// The one writer of the <c>auth_audit_log</c> rows that record a change to a subject's passkeys,
/// authenticators, recovery codes and linked provider identities, staged through
/// <see cref="AuthAuditRows"/> on the context of the write.
/// </summary>
/// <remarks>
/// The target is the subject who holds the credential. The details hold the kind of credential under
/// <c>credential_kind</c> and its row id under <c>credential</c>; a set of recovery codes has no row of
/// its own, so its rows hold how many codes changed under <c>count</c>. They never hold a secret, a code,
/// a key, or a label a person typed. A provider identity's rows hold its row id under <c>identityId</c> and
/// its provider's under <c>providerId</c>, never the external subject, an address or a name.
/// <para>
/// A request that carries no credential proved the subject another way (a recovery session, an invite, a
/// first setup, the sign-in in progress, a notice Apple signed about the account), so the subject is the
/// actor, as <see cref="AuthAuditActor.FromCallerOtherThan"/> has it for the rows of a sign-in.
/// </para>
/// <para>
/// The tenant is the one the writer names, for a change made for a tenant other than the request's; else
/// the one the request is pinned to, read from the scope when the write runs on a context pinned to a
/// subject; else null.
/// </para>
/// </remarks>
internal static class CredentialAudit
{
    internal const string CredentialKey = "credential";
    internal const string KindKey = "credential_kind";
    internal const string CountKey = "count";
    internal const string ReplacedKey = "replaced";
    internal const string IdentityKey = "identityId";
    internal const string ProviderKey = "providerId";
    internal const string MethodKey = "method";
    internal const string AppleEventKey = "appleEvent";
    internal const string Passkey = "passkey";
    internal const string Authenticator = "authenticator";
    internal const string RecoveryCodes = "recovery_codes";

    /// <param name="db">The context that stages the passkey.</param>
    /// <param name="subjectId">The subject who holds the passkey.</param>
    /// <param name="passkeyId">The passkey's row.</param>
    /// <param name="auditTenantId">The tenant the change is made for, when it is not the request's.</param>
    public static void StagePasskeyAdded(NocturneDbContext db, Guid subjectId, Guid passkeyId, Guid? auditTenantId) =>
        Stage(db, AuthAuditEventType.PasskeyAdded, subjectId, Naming(Passkey, passkeyId), auditTenantId);

    /// <inheritdoc cref="StagePasskeyAdded"/>
    public static void StagePasskeyRemoved(NocturneDbContext db, Guid subjectId, Guid passkeyId, Guid? auditTenantId) =>
        Stage(db, AuthAuditEventType.PasskeyRemoved, subjectId, Naming(Passkey, passkeyId), auditTenantId);

    public static void StageAuthenticatorAdded(NocturneDbContext db, Guid subjectId, Guid authenticatorId) =>
        Stage(db, AuthAuditEventType.AuthenticatorAdded, subjectId, Naming(Authenticator, authenticatorId));

    public static void StageAuthenticatorRemoved(NocturneDbContext db, Guid subjectId, Guid authenticatorId) =>
        Stage(db, AuthAuditEventType.AuthenticatorRemoved, subjectId, Naming(Authenticator, authenticatorId));

    public static void StageRecoveryCodesCreated(NocturneDbContext db, Guid subjectId, int count, bool replaced) =>
        Stage(db, AuthAuditEventType.RecoveryCodesCreated, subjectId, new()
        {
            [KindKey] = RecoveryCodes,
            [CountKey] = count,
            [ReplacedKey] = replaced,
        });

    public static void StageRecoveryCodesCancelled(NocturneDbContext db, Guid subjectId, int count) =>
        Stage(db, AuthAuditEventType.RecoveryCodesCancelled, subjectId, new()
        {
            [KindKey] = RecoveryCodes,
            [CountKey] = count,
        });

    /// <param name="db">The context that stages the link.</param>
    /// <param name="subjectId">The subject the identity is linked to.</param>
    /// <param name="identityId">The identity's row.</param>
    /// <param name="providerId">The provider's row.</param>
    /// <param name="audit">What the link's path adds; null for a link of the request's own tenant.</param>
    public static void StageIdentityLinked(
        NocturneDbContext db, Guid subjectId, Guid identityId, Guid providerId, OidcLinkAudit? audit) =>
        Stage(
            db, AuthAuditEventType.OidcIdentityLinked, subjectId,
            NamingIdentity(identityId, providerId, audit?.Method), audit?.TenantId);

    /// <param name="db">The context that stages the removal.</param>
    /// <param name="subjectId">The subject who held the identity.</param>
    /// <param name="identityId">The identity's row.</param>
    /// <param name="providerId">The provider's row.</param>
    /// <param name="auditTenantId">The tenant the change is made for, when it is not the request's.</param>
    /// <param name="method">One of <see cref="OidcIdentityAuditMethod"/>; null for a removal a person asked for.</param>
    /// <param name="appleEvent">The event of the Apple notification that removed it.</param>
    public static void StageIdentityUnlinked(
        NocturneDbContext db, Guid subjectId, Guid identityId, Guid providerId,
        Guid? auditTenantId = null, string? method = null, string? appleEvent = null)
    {
        var details = NamingIdentity(identityId, providerId, method);
        if (appleEvent is not null)
            details[AppleEventKey] = appleEvent;
        Stage(db, AuthAuditEventType.OidcIdentityUnlinked, subjectId, details, auditTenantId);
    }

    private static Dictionary<string, object?> NamingIdentity(Guid identityId, Guid providerId, string? method)
    {
        var details = new Dictionary<string, object?>
        {
            [IdentityKey] = identityId.ToString(),
            [ProviderKey] = providerId.ToString(),
        };
        if (method is not null)
            details[MethodKey] = method;
        return details;
    }

    private static Dictionary<string, object?> Naming(string kind, Guid credentialId) => new()
    {
        [KindKey] = kind,
        [CredentialKey] = credentialId.ToString(),
    };

    private static void Stage(
        NocturneDbContext db, string eventType, Guid subjectId, Dictionary<string, object?> details, Guid? tenantId = null) =>
        AuthAuditRows.Stage(
            db, eventType, tenantId ?? db.TenantIdOrNull ?? ScopeTenant(db), teamId: null, subjectId, details,
            AuthAuditRows.HasNoCaller(db.AuditContext) ? new MemberAccessSource(subjectId) : null);

    private static Guid? ScopeTenant(NocturneDbContext db) =>
        db.ReadContext.TenantId is var tenantId && tenantId != Guid.Empty ? tenantId : null;
}
