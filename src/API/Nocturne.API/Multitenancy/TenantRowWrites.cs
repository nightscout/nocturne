using Microsoft.Extensions.Caching.Memory;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Multitenancy;

/// <summary>
/// The writes of a tenant row that change what <see cref="TenantCacheEviction"/> holds a copy of, each with the
/// eviction of the row as it was and as it is written (<see cref="DbUnitOfWork.EvictAtEnd"/>).
/// </summary>
/// <remarks>
/// The row is read under the locks of <see cref="TenantMembershipRepository.LockSiteAccessAsync"/>, which a change of
/// the share token holds too, so neither the token nor the slug can be replaced between that read and the commit.
/// </remarks>
internal static class TenantRowWrites
{
    /// <summary>Commits <see cref="StageEditAsync"/> on a unit of its own.</summary>
    /// <exception cref="TenantDeletionStartedException">As <see cref="StageEditAsync"/>.</exception>
    public static async Task<TenantRecord?> EditAsync(
        INocturneDbContextFactory contexts, IMemoryCache cache, Guid id, TenantEdit edit, CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(contexts, ct);
        return await unit.CommitAsync(token => StageEditAsync(unit, cache, id, edit, token), ct: ct);
    }

    /// <summary>
    /// Saves <paramref name="edit"/> on <paramref name="unit"/>, inside its commit, and returns the row as
    /// written; null when there is no such tenant. It takes the site's locks, so a unit that locks a membership calls it first.
    /// </summary>
    /// <exception cref="TenantDeletionStartedException">The edit activates a tenant whose deletion has begun.</exception>
    public static async Task<TenantRecord?> StageEditAsync(
        DbUnitOfWork unit, IMemoryCache cache, Guid id, TenantEdit edit, CancellationToken ct)
    {
        var tenants = new TenantRepository(unit);
        if (await ReadToReplaceAsync(unit, tenants, cache, id, ct) is not { } before)
            return null;
        if (edit.IsActive is true && before.DeletionStartedAt is not null)
            throw new TenantDeletionStartedException(id);

        await tenants.UpdateAsync(id, edit, ct);
        await unit.Context.SaveChangesAsync(ct);
        var after = (await tenants.GetAsync(id, ct))!;
        TenantCacheEviction.EvictAtEnd(unit, cache, after.Slug, after.ShareTokenHash);
        return after;
    }

    /// <summary>
    /// Deletes the tenant, if there is one: a delete whose commit landed and is run again finds none. The tenant is
    /// marked and made inactive first, then emptied (<see cref="TenantDrain"/>), then its row is deleted. Each step
    /// commits, so the next call goes on where a cancelled one stopped.
    /// </summary>
    public static async Task DeleteAsync(
        INocturneDbContextFactory contexts, IMemoryCache cache, Guid id, DateTime now, CancellationToken ct)
    {
        if (await EditAsync(contexts, cache, id, new TenantEdit(IsActive: false, DeletionStartedAt: now), ct) is null)
            return;
        await TenantDrain.RunAsync(contexts, id, ct);

        await using var unit = await DbUnitOfWork.OpenAsync(contexts, ct);
        await unit.CommitAsync(
            async token =>
            {
                var tenants = new TenantRepository(unit);
                if (await ReadToReplaceAsync(unit, tenants, cache, id, token) is null)
                    return;

                await TenantDrain.PrepareCascadeAsync(unit.Context, token);
                await tenants.DeleteAsync(id, token);
                await unit.Context.SaveChangesAsync(token);
            },
            ct);
    }

    /// <summary>
    /// The row under the site's locks, held to the commit, with the eviction of what is cached of it registered; null when
    /// there is no such tenant.
    /// </summary>
    public static async Task<TenantRecord?> ReadToReplaceAsync(
        DbUnitOfWork unit, TenantRepository tenants, IMemoryCache cache, Guid id, CancellationToken ct)
    {
        await TenantMembershipRepository.LockSiteAccessAsync(unit, id, ct);
        var tenant = await tenants.GetAsync(id, ct);
        if (tenant is not null)
            TenantCacheEviction.EvictAtEnd(unit, cache, tenant.Slug, tenant.ShareTokenHash);
        return tenant;
    }
}
