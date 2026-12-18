using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// Writes a member invite's row as the test describes it, without the checks of
/// <c>MemberInviteRepository.CreateAsync</c>, for a test of what becomes of an invite whose maker has since
/// lost the access they made it with.
/// </summary>
public static class MemberInviteRows
{
    /// <returns>The id of the stored invite.</returns>
    public static async Task<Guid> StoreMemberInviteAsync(
        this INocturneDbContextFactory contexts, NewMemberInvite invite, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateForTenantAsync(invite.TenantId, ct);
        var id = Guid.CreateVersion7();
        db.MemberInvites.Add(new MemberInviteEntity
        {
            Id = id,
            TenantId = invite.TenantId,
            CreatedBySubjectId = invite.CreatedBySubjectId,
            TokenHash = invite.TokenHash,
            RoleIds = [.. invite.RoleIds],
            DirectPermissions = invite.DirectPermissions?.ToList(),
            Label = invite.Label,
            LimitTo24Hours = invite.LimitTo24Hours,
            AccessEndsAt = invite.AccessEndsAt,
            ExpiresAt = invite.ExpiresAt,
            MaxUses = invite.MaxUses,
            CreatedAt = invite.CreatedAt,
        });
        await db.SaveChangesAsync(ct);
        return id;
    }
}
