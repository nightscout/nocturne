using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Services.ClientDevices;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Applies every consequence of revoking a grant in one place: the <c>RevokedAt</c> stamp, the
/// refresh tokens issued under it, the authorization codes its app has not used, its registered client
/// devices, its push tokens, and its cached guest session.
/// </summary>
/// <remarks>
/// A writer on the caller's <see cref="DbUnitOfWork"/>, never a context it resolves itself, so a
/// platform-admin caller's tenant pin decides which grant the consequences apply to. It stages
/// the grants, their tokens and their devices and saves nothing: the owner commits the unit, so
/// a token cannot outlive its grant or die before it, and whatever else the owner staged lands
/// with them. It registers the eviction of each grant's cached guest session on the unit
/// (<see cref="DbUnitOfWork.EvictAtEnd"/>); a caller that caps grants or removes public year-in-review
/// routes itself registers those with <see cref="EvictAtEnd(DbUnitOfWork, MemberCreationsCap)"/> and
/// <see cref="EvictRoutesAtEnd"/>.
/// </remarks>
public sealed class GrantRevocationService
{
    private readonly GuestSessionCacheService _guestSessionCache;
    private readonly IMemoryCache _cache;

    public GrantRevocationService(GuestSessionCacheService guestSessionCache, IMemoryCache cache)
    {
        _guestSessionCache = guestSessionCache;
        _cache = cache;
    }

    /// <summary>
    /// Stages the revocation of <paramref name="grant"/> with every consequence, as
    /// <see cref="StageAsync(DbUnitOfWork, IReadOnlyCollection{OAuthGrantRecord}, DateTime, CancellationToken)"/> does.
    /// </summary>
    public Task<GrantRevocationOutcome> StageAsync(
        DbUnitOfWork unit,
        OAuthGrantRecord grant,
        DateTime now,
        CancellationToken ct = default) =>
        StageAsync(unit, [grant], now, ct);

    /// <summary>
    /// Stages on <paramref name="unit"/> the revocation of every one of <paramref name="grants"/>
    /// with their refresh tokens, unused authorization codes and device registrations, and the eviction of their
    /// cached guest sessions. Called inside the work the owner of the unit commits.
    /// </summary>
    /// <param name="unit">The caller's unit of work, on the grants' tenant.</param>
    /// <param name="grants">The grants to revoke.</param>
    /// <param name="now">The moment stamped as the revocation time, from the caller's clock.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<GrantRevocationOutcome> StageAsync(
        DbUnitOfWork unit,
        IReadOnlyCollection<OAuthGrantRecord> grants,
        DateTime now,
        CancellationToken ct = default)
    {
        var grantIds = grants.Select(g => g.Id).ToList();
        EvictAtEnd(unit, grants);

        await new OAuthGrantRepository(unit).RevokeAsync(grantIds, now, ct);

        var removedDevices = 0;
        foreach (var grantId in grantIds)
        {
            removedDevices += await unit.Context.RemoveGrantDevicesAsync(grantId, ct);
        }

        await unit.Context.RemovePushTokensOfGrantsAsync(grantIds, ct);

        var tokens = new OAuthTokenRepository(unit);
        var revokedTokens = await tokens.RevokeRefreshTokensOfGrantsAsync(grantIds, now, ct);
        await tokens.ExpireUnusedCodesOfGrantsAsync(grantIds, now, ct);

        return new GrantRevocationOutcome(revokedTokens, removedDevices);
    }

    /// <summary>
    /// Registers on <paramref name="unit"/> the eviction of the cached guest sessions of <paramref name="grants"/>, which
    /// it revokes, caps or deletes. The cached session is what makes such a link stop resolving before its 30-second TTL.
    /// </summary>
    public void EvictAtEnd(DbUnitOfWork unit, IReadOnlyCollection<OAuthGrantRecord> grants)
    {
        foreach (var grant in grants)
            unit.EvictAtEnd(() => _guestSessionCache.Evict(grant.TenantId, grant.Id));
    }

    /// <summary>
    /// Registers on <paramref name="unit"/> the eviction of what <paramref name="cap"/> lowered: guest sessions and
    /// public year-in-review routes.
    /// </summary>
    public void EvictAtEnd(DbUnitOfWork unit, MemberCreationsCap cap)
    {
        EvictAtEnd(unit, cap.Grants);
        EvictRoutesAtEnd(unit, cap.RouteHashes);
    }

    /// <summary>Registers on <paramref name="unit"/> the eviction of the public year-in-review routes it removes or caps.</summary>
    public void EvictRoutesAtEnd(DbUnitOfWork unit, IReadOnlyCollection<string> tokenHashes)
    {
        foreach (var hash in tokenHashes)
            unit.EvictAtEnd(() => WrappedPublicReader.Evict(_cache, hash));
    }

    /// <summary>
    /// Drops the cached permissions of the tenant's public share, which a change of a role or of a member can change.
    /// Whether the share holds the role is not asked: it can gain it until the change commits.
    /// </summary>
    public void EvictPublicAccess(Guid tenantId) => PublicAccessCacheService.Evict(_cache, tenantId);
}

/// <summary>What a revocation changed, for the caller's audit line.</summary>
public sealed record GrantRevocationOutcome(int RevokedRefreshTokenCount, int RemovedDeviceCount);
