using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>A <see cref="MemberChange"/> of one part, judged on the member alone.</summary>
public static class MemberChanges
{
    public static Task<OwnerGuardedChange> SetMemberAccessEndAsync(
        this ITenantService tenants, Guid tenantId, Guid memberId, DateTime? accessEndsAt, DateTime now,
        Func<TenantMemberRecord, bool>? allows, CancellationToken ct = default) =>
        tenants.ChangeMemberAsync(tenantId, memberId, EndingAt(accessEndsAt), now, OnMember(allows), caller: null, ct);

    public static Task<OwnerGuardedChange> ReplaceMemberRolesAsync(
        this ITenantService tenants, Guid tenantId, Guid memberId, IReadOnlyCollection<Guid> removedRoleIds,
        IReadOnlyCollection<Guid> addedRoleIds, Func<TenantMemberRecord, bool>? allows, CancellationToken ct = default) =>
        tenants.ChangeMemberAsync(tenantId, memberId, Replacing(removedRoleIds, addedRoleIds), at: null, OnMember(allows), caller: null, ct);

    public static Task<OwnerGuardedChange> SetAccessEndAsync(
        this DirectMembership membership, Guid tenantId, Guid memberId, DateTime? accessEndsAt, DateTime now,
        Func<TenantMemberRecord, bool>? allows, CancellationToken ct) =>
        membership.ChangeAsync(tenantId, memberId, EndingAt(accessEndsAt), now, OnMember(allows), caller: null, ct);

    public static Task<OwnerGuardedChange> ReplaceRolesAsync(
        this DirectMembership membership, Guid tenantId, Guid memberId, IReadOnlyCollection<Guid> removedRoleIds,
        IReadOnlyCollection<Guid> addedRoleIds, Func<TenantMemberRecord, bool>? allows, CancellationToken ct) =>
        membership.ChangeAsync(tenantId, memberId, Replacing(removedRoleIds, addedRoleIds), at: null, OnMember(allows), caller: null, ct);

    private static MemberChange EndingAt(DateTime? accessEndsAt) => new() { AccessEnd = new MemberAccessEnd(accessEndsAt) };

    private static MemberChange Replacing(IReadOnlyCollection<Guid> removed, IReadOnlyCollection<Guid> added) =>
        new() { RemovedRoleIds = removed, AddedRoleIds = added };

    private static Func<MemberChangeBasis, bool>? OnMember(Func<TenantMemberRecord, bool>? allows) =>
        allows is null ? null : basis => allows(basis.Member);
}
