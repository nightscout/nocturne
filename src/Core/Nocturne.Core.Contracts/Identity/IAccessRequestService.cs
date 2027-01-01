using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;

namespace Nocturne.Core.Contracts.Identity;

/// <summary>Why <see cref="IAccessRequestService.ApproveAsync"/> did or did not approve.</summary>
public enum ApproveAccessRequestOutcome
{
    Approved,
    NotFound,
    NothingGranted,
    GrantRefused,

    /// <summary>The 24-hour limit was asked for with access it does not apply to.</summary>
    ExemptFromHistoryClamp,

    /// <summary>The access would end on a date and gives the owner role.</summary>
    OwnerAccessEnds,

    /// <summary>The caller named another tenant than the one the request was made on.</summary>
    SiteMismatch,

    /// <summary>Nothing tells which tenant the request was made on, or it is gone, so the caller must name one.</summary>
    SiteRequired,

    /// <summary>The tenant the caller named does not exist, or is being deleted.</summary>
    SiteNotFound,

    /// <summary>The approving subject stopped being an active platform administrator while the approval waited.</summary>
    ApproverNoLongerAdmin,
    AlreadyMember,
}

/// <param name="Outcome">What happened; only <see cref="ApproveAccessRequestOutcome.Approved"/> wrote anything.</param>
/// <param name="Refusal">Why the roles or direct permissions were refused, set with <see cref="ApproveAccessRequestOutcome.GrantRefused"/>.</param>
public record ApproveAccessRequestResult(ApproveAccessRequestOutcome Outcome, RoleGrantRefusal? Refusal = null);

/// <param name="Requester">The pending subject.</param>
/// <param name="Site">The tenant they asked to join; null when it is not known or is gone.</param>
public sealed record PendingAccessRequest(SubjectRecord Requester, TenantRecord? Site);

/// <summary>
/// Actions the access requests a person leaves by signing up on a tenant host: a subject held
/// pending until a platform admin approves it.
/// </summary>
/// <remarks>
/// A request is for the tenant it was made on, whichever address the administrator answers it from, and nothing
/// here reads the request's own tenant. That tenant is the one the subject names, or for a subject from before it
/// named one, that of its pending membership request. With neither it is not known, also on a server with one
/// tenant: the one asked for may have been deleted.
/// </remarks>
public interface IAccessRequestService
{
    /// <summary>The pending requests, newest first.</summary>
    Task<IReadOnlyList<PendingAccessRequest>> ListPendingAsync(CancellationToken ct = default);

    /// <summary>
    /// The tenant an answer to the request acts on: the one it was made on, or <paramref name="chosenTenantId"/> when
    /// that is not known or is gone.
    /// </summary>
    /// <param name="subjectId">The pending subject.</param>
    /// <param name="chosenTenantId">The tenant the caller names; null for the request's own.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The tenant, or why there is none.</returns>
    Task<(Guid? TenantId, ApproveAccessRequestOutcome? Refusal)> ResolveSiteAsync(
        Guid subjectId, Guid? chosenTenantId, CancellationToken ct = default);

    /// <summary>
    /// Approves the pending subject and adds it to the tenant, in one commit: a membership that
    /// cannot be written leaves the subject pending. The subject's pending membership request on
    /// that tenant is decided as approved in the same commit. The owners' notifications for the
    /// request are archived after the commit.
    /// </summary>
    /// <param name="subjectId">The pending subject.</param>
    /// <param name="tenantId">The tenant the subject joins, which <see cref="ResolveSiteAsync"/> must still give.</param>
    /// <param name="roleIds">
    /// The roles the membership has. Empty is allowed only with direct permissions.
    /// </param>
    /// <param name="directPermissions">Permissions given to the member directly, beside the roles.</param>
    /// <param name="limitTo24Hours">
    /// Whether the new member may read only the last 24 hours. Refused when what they are given would
    /// exempt them.
    /// </param>
    /// <param name="accessEndsAt">When the membership ends, in UTC; null when it does not.</param>
    /// <param name="granterScopes">
    /// The scopes the approving caller may give: the grant ceiling the requested roles and direct permissions are checked against.
    /// </param>
    /// <param name="decidedBySubjectId">
    /// The approving caller, recorded on the membership request it decides; null for a platform
    /// administrator credential that names no subject.
    /// </param>
    /// <param name="caller">The member who approves; null for a caller held to no membership.</param>
    /// <param name="ct">Stops the approval.</param>
    /// <exception cref="CallerAccessLoweredException"><paramref name="caller"/> holds less than the approval was judged on.</exception>
    Task<ApproveAccessRequestResult> ApproveAsync(
        Guid subjectId,
        Guid tenantId,
        List<Guid> roleIds,
        List<string>? directPermissions,
        bool limitTo24Hours,
        DateTime? accessEndsAt,
        IReadOnlyCollection<string> granterScopes,
        Guid? decidedBySubjectId,
        CallerStanding? caller,
        CancellationToken ct = default);
}
