using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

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

    /// <summary>The request was made on another tenant (<see cref="IAccessRequestService.IsMadeOnAsync"/>).</summary>
    MadeElsewhere,

    /// <summary>Nothing tells which of the server's tenants the request was made on.</summary>
    SiteUnknown,
    AlreadyMember,
}

/// <param name="Outcome">What happened; only <see cref="ApproveAccessRequestOutcome.Approved"/> wrote anything.</param>
/// <param name="Refusal">Why the roles or direct permissions were refused, set with <see cref="ApproveAccessRequestOutcome.GrantRefused"/>.</param>
public record ApproveAccessRequestResult(ApproveAccessRequestOutcome Outcome, RoleGrantRefusal? Refusal = null);

/// <summary>
/// Actions the access requests a person leaves by signing up on a tenant host: a subject held
/// pending until a platform admin approves it.
/// </summary>
public interface IAccessRequestService
{
    /// <summary>
    /// Whether <paramref name="requester"/> asked to join <paramref name="tenantId"/>: only there can the request
    /// be approved into a membership. A request that names no tenant was made on the one tenant of a server that has
    /// one.
    /// </summary>
    Task<bool> IsMadeOnAsync(SubjectRecord requester, Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Approves the pending subject and adds it to the tenant, in one commit: a membership that
    /// cannot be written leaves the subject pending. The subject's pending membership request on
    /// that tenant is decided as approved in the same commit. The owners' notifications for the
    /// request are archived after the commit. With no tenant the subject is approved and joins
    /// none; a request it filed stays pending for that tenant's owner to decide.
    /// </summary>
    /// <param name="subjectId">The pending subject.</param>
    /// <param name="tenantId">The tenant the subject joins; null to approve without joining one.</param>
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
        Guid? tenantId,
        List<Guid> roleIds,
        List<string>? directPermissions,
        bool limitTo24Hours,
        DateTime? accessEndsAt,
        IReadOnlyCollection<string> granterScopes,
        Guid? decidedBySubjectId,
        CallerStanding? caller,
        CancellationToken ct = default);
}
