using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Services.ClientDevices;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Applies every consequence of revoking a grant in one place: the <c>RevokedAt</c> stamp, the
/// refresh tokens issued under it, its registered client devices, and its cached guest session.
/// </summary>
/// <remarks>
/// A writer on the caller's <see cref="DbUnitOfWork"/>, never a context it resolves itself, so a
/// platform-admin caller's tenant pin decides which grant the consequences apply to. It stages
/// the grants, their tokens and their devices and saves nothing: the owner commits the unit, so
/// a token cannot outlive its grant or die before it, and whatever else the owner staged lands
/// with them. The guest session cache is evicted by the owner after the commit, through
/// <see cref="EvictSessions"/>, so a session is never dropped for a revoke that did not land.
/// <para>
/// Every path that removes a member's access hands it to <see cref="Identity.MadeByStop"/> and evicts
/// through it after the commit, so the public year-in-review routes that stop revokes with the member's
/// links are evicted the same way: staged with <see cref="StageRouteEviction"/>, dropped by
/// <see cref="EvictSessions"/>. A staged route whose revoke did not land is dropped by the next eviction
/// of the scope, which costs the public read one lookup and serves nothing it would not.
/// </para>
/// </remarks>
public sealed class GrantRevocationService
{
    private readonly GuestSessionCacheService _guestSessionCache;
    private readonly IMemoryCache _cache;
    private readonly ConcurrentQueue<string> _revokedRoutes = new();

    public GrantRevocationService(GuestSessionCacheService guestSessionCache, IMemoryCache cache)
    {
        _guestSessionCache = guestSessionCache;
        _cache = cache;
    }

    /// <summary>
    /// Holds the hashes of public year-in-review routes a staged revoke removed, for <see cref="EvictSessions"/>
    /// to evict once the owner commits.
    /// </summary>
    public void StageRouteEviction(IEnumerable<string> tokenHashes)
    {
        foreach (var hash in tokenHashes)
            _revokedRoutes.Enqueue(hash);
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
    /// with their refresh tokens and device registrations. The owner commits the unit, then calls
    /// <see cref="EvictSessions"/>.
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

        await new OAuthGrantRepository(unit).RevokeAsync(grantIds, now, ct);

        var removedDevices = 0;
        foreach (var grantId in grantIds)
        {
            removedDevices += await unit.Context.RemoveGrantDevicesAsync(grantId, ct);
        }

        var revokedTokens = await new OAuthTokenRepository(unit)
            .RevokeRefreshTokensOfGrantsAsync(grantIds, now, ct);

        return new GrantRevocationOutcome(revokedTokens, removedDevices);
    }

    /// <summary>
    /// Drops the cached guest sessions of <paramref name="grants"/>, once their revocation has
    /// committed. The cached session is what makes a revoked link stop resolving before its
    /// 30-second TTL, so it is evicted on every revoke path, not only the ones that enter
    /// <see cref="GuestLinkService"/>.
    /// </summary>
    /// <remarks>Also evicts the routes staged with <see cref="StageRouteEviction"/>.</remarks>
    public void EvictSessions(IEnumerable<OAuthGrantRecord> grants)
    {
        foreach (var grant in grants)
        {
            _guestSessionCache.Evict(grant.TenantId, grant.Id);
        }

        while (_revokedRoutes.TryDequeue(out var hash))
            WrappedPublicReader.Evict(_cache, hash);
    }
}

/// <summary>What a revocation changed, for the caller's audit line.</summary>
public sealed record GrantRevocationOutcome(int RevokedRefreshTokenCount, int RemovedDeviceCount);
