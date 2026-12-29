using Nocturne.Core.Models.Identity;

namespace Nocturne.Core.Contracts.Multitenancy;

/// <summary>
/// Manages tenant membership invite links: creation, acceptance, listing, and revocation.
/// Invites grant specified roles and optional direct permissions when accepted by a subject.
/// </summary>
/// <seealso cref="ITenantService"/>
/// <seealso cref="ITenantRoleService"/>
public interface IMemberInviteService
{
    /// <summary>
    /// Path of the join page an invite URL points at. Also read back when a login started from
    /// that page, so the minted link and the link that is recognized cannot drift apart.
    /// </summary>
    public const string JoinPath = "/join";

    /// <summary>Query parameter carrying the invite token on <see cref="JoinPath"/>.</summary>
    public const string TokenQueryParameter = "token";

    /// <summary>The problem code of <see cref="MakerMayNotGiveDetail"/>.</summary>
    public const string MakerMayNotGiveCode = "member_invite_maker_may_not_give";

    /// <summary>The problem code of <see cref="RemovedSinceDetail"/>.</summary>
    public const string RemovedSinceCode = "member_invite_removed_since";

    /// <summary>The refusal of an invite whose maker may no longer give what it gives.</summary>
    public const string MakerMayNotGiveDetail =
        "The person who made this invite can no longer give this access. Ask for a new invite.";

    /// <summary>The refusal of a person who was removed after the invite was made.</summary>
    public const string RemovedSinceDetail =
        "You were removed from this site after this invite was made. Ask for a new invite.";

    /// <summary>
    /// Creates a new invite link that grants the specified roles and permissions when accepted.
    /// </summary>
    /// <param name="tenantId">The tenant the invite joins.</param>
    /// <param name="createdBySubjectId">Subject creating the invite.</param>
    /// <param name="granterPermissions">
    /// Permissions the creating caller holds. The invite's roles and direct permissions are
    /// validated against this set, so an invite cannot carry more access than its creator has.
    /// </param>
    /// <param name="roleIds">Roles the invite assigns; must belong to <paramref name="tenantId"/>.</param>
    /// <param name="accessEndsAt">
    /// When the membership the invite creates ends, in UTC; null when it does not.
    /// </param>
    /// <param name="directPermissions">Direct permission atoms the invite assigns.</param>
    /// <param name="label">Optional label recorded on the invite and the resulting membership.</param>
    /// <param name="expiresInDays">Days until the invite expires.</param>
    /// <param name="maxUses">Optional cap on the number of acceptances.</param>
    /// <param name="limitTo24Hours">Whether the resulting membership is clamped to 24 hours of data.</param>
    /// <param name="baseUrl">
    /// Origin the invite URL is built on: the site origin the API's <c>PublicSiteOriginExtensions.PublicSiteOrigin</c> names for the request.
    /// </param>
    /// <param name="maker"><paramref name="createdBySubjectId"/> as the member the request read; null for a caller held to no membership.</param>
    /// <returns>
    /// The invite, or with nothing stored, <see cref="MemberInviteCreationRefusal.MakerNotInForce"/> or
    /// <see cref="MemberInviteCreationRefusal.MakerAccessFromTeam"/>.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when no roles or permissions are supplied, a role does not belong to the tenant,
    /// the grant exceeds <paramref name="granterPermissions"/>, or an invite that gives the owner role
    /// would end.
    /// </exception>
    /// <exception cref="CallerAccessLoweredException"><paramref name="maker"/> holds less than the invite was judged on.</exception>
    Task<MemberInviteOutcome> CreateInviteAsync(
        Guid tenantId,
        Guid createdBySubjectId,
        IEnumerable<string> granterPermissions,
        List<Guid> roleIds,
        DateTime? accessEndsAt,
        string baseUrl,
        CallerStanding? maker,
        List<string>? directPermissions = null,
        string? label = null,
        int expiresInDays = 7,
        int? maxUses = null,
        bool limitTo24Hours = false);

    /// <summary>
    /// Retrieves invite details by token, or null when no invite of <paramref name="tenantId"/>
    /// carries that token.
    /// </summary>
    /// <param name="token">The opaque token from the invite URL.</param>
    /// <param name="tenantId">
    /// The tenant the request resolved to. An invite is only ever presentable on the tenant it was
    /// minted for: the join page, the anonymous passkey signup and the accept endpoint all run on
    /// the tenant host, and each acts on the tenant they resolved rather than the one named by the
    /// token.
    /// </param>
    Task<MemberInviteInfo?> GetInviteByTokenAsync(string token, Guid tenantId);

    /// <summary>
    /// Whether <paramref name="subjectId"/> was removed from the invite's tenant after the invite was made, so it lets
    /// them in no more. It still lets in everybody else.
    /// </summary>
    Task<bool> WasRemovedSinceAsync(MemberInviteInfo invite, Guid subjectId);

    /// <summary>Accepts an invite and adds the subject as a member of the tenant.</summary>
    /// <param name="token">The opaque token from the invite URL.</param>
    /// <param name="acceptingSubjectId">The subject joining the tenant.</param>
    /// <param name="tenantId">
    /// The tenant the request resolved to; an invite belonging to any other tenant is refused as
    /// <c>invalid_token</c>.
    /// </param>
    Task<AcceptMemberInviteResult> AcceptInviteAsync(string token, Guid acceptingSubjectId, Guid tenantId);

    /// <summary>
    /// Accepts an invite for a subject that was created to enrol under <paramref name="username"/>, and
    /// stores the username on the membership it makes, so the tenant's unique username index decides
    /// between two enrolments that chose the same one.
    /// </summary>
    /// <param name="token">The opaque token from the invite URL.</param>
    /// <param name="acceptingSubjectId">The subject joining the tenant.</param>
    /// <param name="tenantId">As for <see cref="AcceptInviteAsync"/>.</param>
    /// <param name="username">The normalized username the enrolment chose.</param>
    /// <returns>
    /// As <see cref="AcceptInviteAsync"/>, or the <see cref="AcceptMemberInviteResult.UsernameTakenCode"/>
    /// refusal, with nothing stored, when a member of the tenant already holds the username.
    /// </returns>
    Task<AcceptMemberInviteResult> AcceptEnrolmentAsync(
        string token, Guid acceptingSubjectId, Guid tenantId, string username);

    /// <summary>Returns all invites for the specified tenant, including usage history.</summary>
    Task<List<MemberInviteInfo>> GetInvitesForTenantAsync(Guid tenantId);

    /// <summary>Revokes an invite so it can no longer be accepted.</summary>
    Task<bool> RevokeInviteAsync(Guid inviteId, Guid tenantId);
}

/// <summary>What creating an invite did: the invite and its link, or why there is none.</summary>
public record MemberInviteOutcome(MemberInviteResult? Invite, MemberInviteCreationRefusal? Refusal);

/// <summary>
/// Result returned when a new invite link is created via <see cref="IMemberInviteService.CreateInviteAsync"/>.
/// </summary>
/// <param name="Id">The invite's id, which revokes it.</param>
/// <param name="Token">The opaque token embedded in the invite URL.</param>
/// <param name="InviteUrl">The full URL that the invitee should visit to accept.</param>
/// <param name="ExpiresAt">The UTC timestamp after which the invite is no longer valid.</param>
/// <param name="CreatedByName">
/// The inviter's display name, as the join page will show it. Empty when the subject has none.
/// </param>
public record MemberInviteResult(
    Guid Id,
    string Token,
    string InviteUrl,
    DateTime ExpiresAt,
    string CreatedByName);

/// <summary>
/// Detailed view of an invite, including its current validity state and usage history.
/// </summary>
/// <param name="Id">The invite's id, which revokes it.</param>
/// <param name="TenantId">The tenant the invite joins.</param>
/// <param name="TenantName">The tenant's display name; empty when it is not known.</param>
/// <param name="CreatedByName">The display name of the member who made the invite; empty when they have none.</param>
/// <param name="RoleIds">The roles the invite was made with, including any deleted since.</param>
/// <param name="DirectPermissions">Permissions the invite gives directly, beside its roles.</param>
/// <param name="Label">The label the invite was given.</param>
/// <param name="LimitTo24Hours">
/// Whether the membership the invite creates reads only the last 24 hours.
/// </param>
/// <param name="ExpiresAt">The UTC time after which the invite can no longer be accepted.</param>
/// <param name="MaxUses">How many times the invite can be accepted; null for no cap.</param>
/// <param name="UseCount">How many times it has been accepted.</param>
/// <param name="IsValid">
/// Whether the invite can be accepted: unexpired, unrevoked, under its cap and made by a subject who is a
/// member in force and may still give what it gives.
/// </param>
/// <param name="IsExpired">Whether <paramref name="ExpiresAt"/> has passed.</param>
/// <param name="IsRevoked">
/// Whether the invite was revoked, or its maker is no longer a member in force, so it reads as the
/// revoked invite an accept refuses.
/// </param>
/// <param name="CreatedAt">When the invite was made, in UTC.</param>
/// <param name="UsedBy">Who accepted the invite, and when.</param>
/// <param name="RoleNames">Names of the invite's roles that still exist.</param>
/// <param name="Permissions">
/// What accepting the invite grants: the permissions of <paramref name="RoleNames"/> unioned with
/// the direct permissions, as a member's effective permissions are.
/// </param>
/// <param name="AccessEndsAt">When the membership the invite creates ends, in UTC; null when it does not.</param>
/// <param name="OutlastsCaller">
/// Whether the caller the invite was read for has an end date and the access the invite gives
/// outlasts it, so the caller may not revoke it. Always false when read for no caller.
/// </param>
public record MemberInviteInfo(
    Guid Id,
    Guid TenantId,
    string TenantName,
    string CreatedByName,
    List<Guid> RoleIds,
    List<string>? DirectPermissions,
    string? Label,
    bool LimitTo24Hours,
    DateTime ExpiresAt,
    int? MaxUses,
    int UseCount,
    bool IsValid,
    bool IsExpired,
    bool IsRevoked,
    DateTime CreatedAt,
    List<InviteUsageInfo> UsedBy,
    List<string> RoleNames,
    List<string> Permissions,
    DateTime? AccessEndsAt,
    bool OutlastsCaller = false)
{
    /// <summary>
    /// Whether the invite is not valid only because its maker, a member in force, may no longer give what it gives.
    /// It works again if they may once more.
    /// </summary>
    public bool MakerMayNotGive { get; init; }
}

/// <summary>
/// What the holder of an invite link is shown before joining. Anonymous, so it carries only what
/// the invitee needs: not the invite's private label, nor who else has joined through it.
/// </summary>
/// <param name="TenantName">The tenant's display name.</param>
/// <param name="CreatedByName">The inviter's display name.</param>
/// <param name="RoleNames">See <see cref="MemberInviteInfo.RoleNames"/>.</param>
/// <param name="Permissions">See <see cref="MemberInviteInfo.Permissions"/>.</param>
/// <param name="LimitTo24Hours">Whether the invitee will see only the last 24 hours of data.</param>
/// <param name="ExpiresAt">When the link stops working.</param>
/// <param name="GrantsAccess">
/// False when accepting would grant nothing, for example once every role on the invite is deleted.
/// </param>
/// <param name="IsViewOnlyForRecordsAndAccess">
/// See <see cref="Nocturne.Core.Models.Authorization.Scope.IsViewOnlyForRecordsAndAccess"/>.
/// </param>
/// <param name="Viewer">Where the caller stands relative to the invite.</param>
/// <param name="AccessEndsAt">When the membership the invite creates ends, in UTC; null when it does not.</param>
/// <param name="AcknowledgesForEveryone">
/// Whether an acknowledgement by the invitee, once they join, applies to everyone the alert reaches rather than
/// muting it for them alone (<see cref="Nocturne.Core.Models.Authorization.MemberScopeResolver.AcknowledgesForEveryone"/>).
/// </param>
public record JoinInviteInfo(
    string TenantName,
    string CreatedByName,
    List<string> RoleNames,
    List<string> Permissions,
    bool LimitTo24Hours,
    DateTime ExpiresAt,
    bool GrantsAccess,
    bool IsViewOnlyForRecordsAndAccess,
    InviteViewer? Viewer,
    DateTime? AccessEndsAt,
    bool AcknowledgesForEveryone);

/// <summary>
/// Where the caller of the join page's invite lookup stands relative to the invite.
/// </summary>
/// <param name="SubjectId">The signed-in caller's subject, or null when nobody is signed in.</param>
/// <param name="Name">The signed-in caller's display name.</param>
/// <param name="IsMember">
/// Whether that subject was already let in to the invite's tenant directly, which the invite would repeat.
/// Access through a team alone is not, so a team's staff member can still accept.
/// </param>
/// <param name="WasRemovedSince">Whether that subject was removed after the invite was made, so it does not let them in.</param>
public record InviteViewer(
    Guid? SubjectId,
    string? Name,
    bool IsMember,
    bool WasRemovedSince);

/// <summary>
/// Records a single usage of an invite: which subject accepted it and when.
/// </summary>
public record InviteUsageInfo(
    Guid SubjectId,
    string? Name,
    DateTime JoinedAt);

/// <summary>
/// Result of accepting an invite via <see cref="IMemberInviteService.AcceptInviteAsync"/>.
/// On failure, <see cref="ErrorCode"/> and <see cref="ErrorDescription"/> describe the reason.
/// </summary>
public record AcceptMemberInviteResult(
    bool Success,
    string? ErrorCode = null,
    string? ErrorDescription = null,
    Guid? MembershipId = null)
{
    /// <summary>The <see cref="ErrorCode"/> of an enrolment whose username a member of the tenant holds.</summary>
    public const string UsernameTakenCode = "username_taken";
}
