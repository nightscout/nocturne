namespace Nocturne.Core.Contracts.Multitenancy;

/// <summary>
/// The member a change is made for, whose own membership the change reads again under its locks and is judged on.
/// A change made for no member (the instance key, platform access, the system) carries null instead, and reads nothing.
/// </summary>
/// <param name="SubjectId">The caller.</param>
/// <param name="Clock">Read under the locks, so access that ended while the change waited gives nothing.</param>
/// <param name="Covers">
/// Whether the membership as read under the locks still gives everything the change was judged on. False stops the
/// change with <see cref="CallerAccessLoweredException"/>.
/// </param>
public sealed record CallerStanding(Guid SubjectId, TimeProvider Clock, Func<TenantMembershipFacts, bool> Covers);

/// <summary>
/// The caller held less under the locks of their change than the request judged it on. The change's unit is not
/// committed, so nothing is stored, and the endpoint judges the change again on what the caller holds now.
/// </summary>
public sealed class CallerAccessLoweredException(bool stillMember) : Exception
{
    /// <summary>False when the caller's account is inactive or gone, or they hold no membership in force.</summary>
    public bool StillMember { get; } = stillMember;
}
