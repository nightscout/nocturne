using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Who performed an audited action, when that is not the subject the action was performed on.
/// </summary>
/// <param name="SubjectId">The acting subject, when the caller has one of its own.</param>
/// <param name="Credential">
/// Identifies the acting credential for callers with no subject, e.g.
/// <c>InstanceKey:&lt;fingerprint&gt;</c> or <c>Guest:&lt;grant id&gt;</c>. Never carries key
/// material; see <see cref="AuthContext.CredentialFingerprint"/>.
/// </param>
public sealed record AuthAuditActor(Guid? SubjectId, string? Credential)
{
    private const string UnknownCredential = "unknown";

    /// <summary>
    /// Describes the caller behind <paramref name="auth"/> as an actor. Returns an actor in every
    /// case, including an unauthenticated request, so that a caller acting on someone else's
    /// behalf is never mistaken for that someone acting on their own.
    /// </summary>
    public static AuthAuditActor From(AuthContext? auth) => auth is null
        ? new AuthAuditActor(null, UnknownCredential)
        : Of(auth.SubjectId, auth.AuthType.ToString(), auth.CredentialFingerprint, auth.TokenId);

    /// <summary>
    /// Describes the caller a scope's <paramref name="audit"/> context names, in the same order as
    /// <see cref="From(AuthContext?)"/>: its subject, else its fingerprint, else its grant, else its type.
    /// </summary>
    public static AuthAuditActor From(IAuditContext audit) =>
        Of(audit.SubjectId, audit.AuthType ?? UnknownCredential, audit.CredentialFingerprint, audit.TokenId);

    private static AuthAuditActor Of(Guid? subjectId, string authType, string? fingerprint, Guid? tokenId) =>
        subjectId is not null ? new AuthAuditActor(subjectId, null)
        : fingerprint is not null ? new AuthAuditActor(null, $"{authType}:{fingerprint}")
        : tokenId is not null ? new AuthAuditActor(null, $"{authType}:{tokenId}")
        : new AuthAuditActor(null, authType);

    /// <summary>
    /// The caller behind <paramref name="auth"/> when they are distinguishable from
    /// <paramref name="subjectId"/>, otherwise null.
    /// </summary>
    /// <remarks>
    /// A credential with no subject of its own is always worth naming, since it can never be the
    /// subject the event happened to: <see cref="From(AuthContext?)"/> identifies it by its fingerprint, or by
    /// the grant it authenticated with when it has no fingerprint (a guest session). Only an
    /// unauthenticated request has no caller to name — a login carries
    /// <see cref="AuthContext.Unauthenticated"/> until it succeeds — so it yields null and leaves
    /// the subject as its own actor.
    /// </remarks>
    public static AuthAuditActor? FromCallerOtherThan(AuthContext? auth, Guid? subjectId) =>
        auth is { IsAuthenticated: true } && (auth.SubjectId is null || auth.SubjectId != subjectId)
            ? From(auth)
            : null;
}

/// <summary>
/// Service for recording authentication and authorization audit events.
/// </summary>
/// <remarks>
/// The three audit tables (<c>auth_audit_log</c>, <c>mutation_audit_log</c>, <c>read_access_log</c>)
/// share one vocabulary, so a query across them reads the same. The actor is the caller who
/// performed the action: <c>actor_subject_id</c> in all three, with <c>actor_credential</c> in
/// <c>auth_audit_log</c> for a caller that has no subject. <c>mutation_audit_log</c> and
/// <c>read_access_log</c> also hold the caller's display name in <c>actor_name</c>. The target is
/// the subject the action was performed on, and only <c>auth_audit_log</c> has one:
/// <c>target_subject_id</c>. An actor and a target that are the same subject mean the subject acted
/// for themselves, and <c>actor_subject_id</c> then repeats <c>target_subject_id</c>.
/// </remarks>
public interface IAuthAuditService
{
    /// <summary>
    /// Log an authentication or authorization event.
    /// </summary>
    /// <param name="eventType">One of the <see cref="AuthAuditEventType"/> constants.</param>
    /// <param name="targetSubjectId">The subject the event happened to, if known.</param>
    /// <param name="success">Whether the event succeeded.</param>
    /// <param name="ipAddress">Client IP address.</param>
    /// <param name="userAgent">Client user-agent string.</param>
    /// <param name="errorMessage">Error message on failure.</param>
    /// <param name="detailsJson">Additional details as a JSON string (stored as jsonb).</param>
    /// <param name="refreshTokenId">Related refresh token, if applicable.</param>
    /// <param name="actor">
    /// Who performed the action, when that is someone other than <paramref name="targetSubjectId"/>.
    /// Defaults to the caller on the current request per
    /// <see cref="AuthAuditActor.FromCallerOtherThan"/>; pass one explicitly only where the actor
    /// is not that caller.
    /// </param>
    /// <param name="tenantId">
    /// The tenant the action targeted. Defaults to the tenant the request is pinned to; pass one
    /// explicitly for an action against a tenant other than the caller's own.
    /// </param>
    Task LogAsync(string eventType, Guid? targetSubjectId, bool success,
        string? ipAddress = null, string? userAgent = null,
        string? errorMessage = null, string? detailsJson = null,
        Guid? refreshTokenId = null,
        AuthAuditActor? actor = null,
        Guid? tenantId = null);

    /// <summary>
    /// Logs an event that belongs to the instance and to no tenant, with no tenant id whatever tenant the
    /// request is pinned to. Its details say <see cref="AuthAuditKind.Global"/>.
    /// <paramref name="eventType"/> is one of the <see cref="AuthAuditEventType"/> constants, and
    /// <paramref name="actor"/> is as for <see cref="LogAsync"/>.
    /// </summary>
    Task LogInstanceWideAsync(string eventType, bool success,
        string? ipAddress = null, string? userAgent = null,
        string? errorMessage = null, string? detailsJson = null,
        AuthAuditActor? actor = null);

    /// <summary>
    /// Logs a role given to or taken from a subject across every tenant, as a row of
    /// <see cref="AuthAuditKind.Global"/>, whatever tenant the request is pinned to.
    /// <paramref name="eventType"/> is <see cref="AuthAuditEventType.RoleAssigned"/> or
    /// <see cref="AuthAuditEventType.RoleRemoved"/>, and <paramref name="actor"/> is as for
    /// <see cref="LogAsync"/>.
    /// </summary>
    Task LogGlobalRoleChangeAsync(string eventType, Guid subjectId, string role, AuthAuditActor? actor = null);
}
