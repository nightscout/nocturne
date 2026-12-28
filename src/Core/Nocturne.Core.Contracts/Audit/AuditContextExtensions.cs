using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Audit;

/// <summary>
/// Shared predicate for the code paths that append mutation audit rows (the save interceptor
/// and the bulk delete/soft-delete helpers), so they agree on what counts as an unattributed
/// mutation.
/// </summary>
public static class AuditContextExtensions
{
    /// <summary>
    /// True when a mutation carries no human actor: either an explicitly system-attributed
    /// context (<see cref="IAuditContext.IsSystem"/>), or no context at all. A context is null
    /// when the DbContext belongs to no DI scope (one from a root-resolved factory, which a
    /// singleton or hosted service holds), and writing it would produce an audit row whose actor,
    /// auth type and endpoint are all null. Such mutations are not recorded; their provenance is
    /// already on the records themselves (<c>data_source</c>).
    /// </summary>
    public static bool IsSystemMutation(this IAuditContext? auditContext)
        => auditContext is null || auditContext.IsSystem;

    /// <summary>
    /// The credential types whose <see cref="IAuditContext.TokenId"/> is an <c>oauth_grants</c> id.
    /// A session or platform cookie carries a JWT id there instead.
    /// </summary>
    private static readonly HashSet<string> GrantBacked =
    [
        nameof(AuthType.OAuthAccessToken),
        nameof(AuthType.ApiKey),
        nameof(AuthType.DirectGrant),
        nameof(AuthType.LegacyJwt),
        nameof(AuthType.Guest),
    ];

    /// <summary>
    /// True for a write a signed-in person makes: a session, or a platform admin's access to the tenant. A
    /// credential with a grant behind it is an app or an uploader, whoever owns it.
    /// </summary>
    public static bool IsPerson(this IAuditContext? auditContext) =>
        auditContext is { IsSystem: false } && WasPerson(auditContext.AuthType, auditContext.SubjectId, auditContext.WriterGrantId);

    /// <summary><see cref="IsPerson"/> for the actor a stored audit row names.</summary>
    public static bool WasPerson(string? authType, Guid? subjectId, Guid? grantId) =>
        subjectId is not null && grantId is null
        && Enum.TryParse<AuthType>(authType, out var type)
        && IsPersonCredential(type);

    /// <summary>Whether a person signs in with <paramref name="authType"/>, as <see cref="IsPerson"/> asks.</summary>
    public static bool IsPersonCredential(AuthType authType) =>
        SessionCredentials.IsSession(authType) || authType == AuthType.PlatformAccess;

    /// <summary>
    /// True for a write a connector or another job of Nocturne's own makes. An uploader's batch, which is
    /// system-attributed only to stay out of the audit log, keeps its <see cref="IAuditContext.WriterGrantId"/>.
    /// </summary>
    public static bool IsSystemWriter(this IAuditContext? auditContext) =>
        auditContext.IsSystemMutation() && auditContext?.WriterGrantId is null;

    /// <summary>The grant the actor's credential authenticates under, or null when it has none.</summary>
    public static Guid? GrantId(this IAuditContext? auditContext) =>
        auditContext is { IsSystem: false } ? GrantIdOf(auditContext.AuthType, auditContext.TokenId) : null;

    /// <summary><see cref="GrantId"/> for the actor a stored audit row names.</summary>
    public static Guid? GrantIdOf(string? authType, Guid? tokenId) =>
        authType is not null && GrantBacked.Contains(authType) ? tokenId : null;
}
