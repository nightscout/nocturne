using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// What the member who made an invite may give now. An invite gives only that: it is refused when they may no longer
/// give one of its permissions or make an invite at all, and its history limit and end are no wider than theirs.
/// </summary>
/// <remarks>
/// The maker's own session bounds nothing, so what they may give is what a new sign-in of theirs could
/// (<see cref="HttpContextExtensions.CallerGrantCeiling"/>). A platform admin gives more than their membership does.
/// </remarks>
internal sealed record InviteMaker
{
    private bool IsPlatformAdmin { get; init; }

    /// <summary>Whether the maker holds a membership in force; without one the invite reads as revoked.</summary>
    public bool IsMember { get; private init; }

    private GrantCeiling? Ceiling { get; init; }

    /// <summary>The maker as <paramref name="read"/>; one with no account, a turned off one or no direct access gives nothing.</summary>
    public static InviteMaker Of(SubjectMembershipRead? read) => read switch
    {
        { IsPlatformAdmin: true } => new InviteMaker { IsPlatformAdmin = true, IsMember = read.Membership is not null },
        { IsActive: true, Membership: { } held } => new InviteMaker { Ceiling = GrantCeiling.OfMembership(held), IsMember = true },
        _ => new InviteMaker { IsMember = read?.Membership is not null },
    };

    public bool MayGive(IReadOnlyCollection<string> permissions) =>
        IsPlatformAdmin || Ceiling is not null && Covers(Ceiling, permissions);

    public bool Limits(MemberInviteRecord invite) =>
        invite.LimitTo24Hours || Ceiling is { HistoryClamped: true };

    public DateTime? EndOf(MemberInviteRecord invite) =>
        TimeBounds.Earlier(invite.AccessEndsAt, Ceiling?.AccessEndsAt);

    /// <summary>
    /// The maker for the join to read again under its locks, judged on what it gives; null for a platform admin.
    /// </summary>
    public CallerStanding? Standing(MemberInviteRecord invite, IReadOnlyCollection<string> permissions, TimeProvider clock) =>
        IsPlatformAdmin
            ? null
            : new CallerStanding(invite.CreatedBySubjectId, clock, held =>
                GrantCeiling.OfMembership(held) is { } now
                && Covers(now, permissions)
                && !MembershipLiveness.Outlasts(now.AccessEndsAt, EndOf(invite))
                && (!now.HistoryClamped || Limits(invite)));

    private static bool Covers(GrantCeiling ceiling, IReadOnlyCollection<string> permissions) =>
        Scope.Satisfies(ceiling.Scopes, Scope.MembersInvite)
        && Scope.ValidateGrant(permissions, ceiling.Scopes) is null;
}
