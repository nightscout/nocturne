using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IOAuthTokenRepository"/> over <see cref="NocturneDbContext"/>, one context per call,
/// or the caller's <see cref="DbUnitOfWork"/> when constructed over one. A claim is an
/// <c>ExecuteUpdate</c> whose predicate is the state it claims from, so the row's lock, not the
/// change tracker, decides the winner.
/// </summary>
/// <remarks>
/// Registered transient, like the factory it holds: the hosted cleanup sweep is a singleton, and
/// resolving the repository from the root gives it the root factory, which reads as no one and is
/// pinned per tenant on the sweep's call.
/// </remarks>
public class OAuthTokenRepository : IOAuthTokenRepository
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;

    /// <summary>A repository whose calls each open their own context and save what they write.</summary>
    public OAuthTokenRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <summary>
    /// A repository whose calls run on <paramref name="unit"/>, which the caller owns and saves. A
    /// claim is still one statement, run inside the unit's transaction.
    /// </summary>
    public OAuthTokenRepository(DbUnitOfWork unit)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
    }

    private ValueTask<DbContextLease> OpenAsync(CancellationToken ct) => DbContextLease.OpenAsync(_unit, _contexts, ct);

    private async ValueTask<NocturneDbContext> OpenForTenantAsync(Guid tenantId, CancellationToken ct) =>
        await (_contexts ?? throw new InvalidOperationException(
                "A repository over a unit of work runs on the unit's tenant and cannot pin another."))
            .CreateForTenantAsync(tenantId, ct);

    private Task SaveAsync(NocturneDbContext db, CancellationToken ct) =>
        _unit is null ? db.SaveChangesAsync(ct) : Task.CompletedTask;

    /// <inheritdoc/>
    public virtual async Task StoreAuthorizationCodeAsync(NewAuthorizationCode code, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var unused = await db.OAuthAuthorizationCodes
            .Where(c => c.ClientEntityId == code.ClientEntityId && c.SubjectId == code.SubjectId
                && c.RedeemedAt == null && c.ExpiresAt > now)
            .ToListAsync(ct);
        foreach (var older in unused)
            older.ExpiresAt = now;

        db.OAuthAuthorizationCodes.Add(new OAuthAuthorizationCodeEntity
        {
            ClientEntityId = code.ClientEntityId,
            SubjectId = code.SubjectId,
            CodeHash = code.CodeHash,
            Scopes = code.Scopes.ToList(),
            RedirectUri = code.RedirectUri,
            CodeChallenge = code.CodeChallenge,
            ExpiresAt = code.ExpiresAt,
            LimitTo24Hours = code.LimitTo24Hours,
        });
        await SaveAsync(db, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> TryClaimAuthorizationCodeAsync(string codeHash, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var claimed = await lease.Context.OAuthAuthorizationCodes
            .Where(c => c.CodeHash == codeHash && c.RedeemedAt == null && c.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RedeemedAt, now), ct);
        return claimed == 1;
    }

    /// <inheritdoc/>
    public virtual async Task ExpireAuthorizationCodeAsync(string codeHash, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        await lease.Context.OAuthAuthorizationCodes
            .Where(c => c.CodeHash == codeHash && c.RedeemedAt == null && c.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAt, now), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<AuthorizationCodeRecord?> FindAuthorizationCodeAsync(string codeHash, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var code = await lease.Context.OAuthAuthorizationCodes
            .AsNoTracking()
            .Include(c => c.Client)
            .FirstOrDefaultAsync(c => c.CodeHash == codeHash, ct);
        return code is null ? null : new AuthorizationCodeRecord(
            code.Id,
            code.ClientEntityId,
            code.Client?.ClientId,
            code.SubjectId,
            code.Scopes,
            code.RedirectUri,
            code.CodeChallenge,
            code.ExpiresAt,
            code.RedeemedAt,
            code.LimitTo24Hours);
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> StoreRefreshTokenAsync(NewOAuthRefreshToken token, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = new OAuthRefreshTokenEntity
        {
            TenantId = token.TenantId,
            GrantId = token.GrantId,
            TokenHash = token.TokenHash,
            ExpiresAt = token.ExpiresAt,
        };
        db.OAuthRefreshTokens.Add(entity);
        await SaveAsync(db, ct);
        return entity.Id;
    }

    /// <inheritdoc/>
    public virtual async Task<OAuthRefreshTokenRecord?> FindRefreshTokenAsync(string tokenHash, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return ToRecord(await TokensWithGrant(lease.Context).FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct));
    }

    /// <inheritdoc/>
    public virtual async Task<RefreshTokenStanding> JudgeRefreshTokenAsync(
        Guid tokenId, RefreshReuseGrace grace, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return Judge(await ReadChainAsync(lease.Context, tokenId, ct), grace, now);
    }

    /// <inheritdoc/>
    public virtual async Task<RefreshTokenStanding> RedeemRefreshTokenAsync(
        Guid tokenId, NewOAuthRefreshToken successor, RefreshReuseGrace grace, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var successorId = Guid.CreateVersion7();
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                var standing = Judge(await LockChainAsync(db, tokenId, token), grace, now);
                if (!standing.IsRedeemable())
                    return standing;

                db.OAuthRefreshTokens.Add(new OAuthRefreshTokenEntity
                {
                    Id = successorId,
                    TenantId = successor.TenantId,
                    GrantId = successor.GrantId,
                    TokenHash = successor.TokenHash,
                    ExpiresAt = successor.ExpiresAt,
                    RotatedFromId = tokenId,
                });
                await db.SaveChangesAsync(token);

                var presented = db.OAuthRefreshTokens.Where(t => t.Id == tokenId);
                if (standing == RefreshTokenStanding.Concurrent)
                {
                    await presented.ExecuteUpdateAsync(
                        s => s.SetProperty(t => t.GraceRedemptions, t => t.GraceRedemptions + 1), token);
                    return standing;
                }

                await db.OAuthRefreshTokens
                    .Where(t => t.GrantId == successor.GrantId && t.RotatedFromId == tokenId
                        && t.Id != successorId && t.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(t => t.RevokedAt, now)
                        .SetProperty(t => t.ReplacedById, successorId), token);
                await presented.ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.RevokedAt, now)
                    .SetProperty(t => t.ReplacedById, successorId)
                    .SetProperty(t => t.GraceRedemptions, 0), token);
                return standing;
            },
            verifySucceeded: async (standing, token) =>
                standing.IsRedeemable() && await db.OAuthRefreshTokens.AnyAsync(t => t.Id == successorId, token),
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RevokeRefreshTokenAsync(Guid tokenId, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var grantIds = await db.OAuthRefreshTokens.Where(t => t.Id == tokenId).Select(t => t.GrantId).ToArrayAsync(token);
                await db.HoldGrantsAsync(grantIds, token);
                var chain = await LockChainAsync(db, tokenId, token);
                var ended = chain switch
                {
                    { RevokedAt: null } => [tokenId],
                    { ReplacementsAreUnused: true } => chain.Replacements.Select(r => r.Id).ToList(),
                    _ => new List<Guid>(),
                };
                var signedOut = await db.OAuthRefreshTokens
                    .Where(t => ended.Contains(t.Id) && t.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), token) > 0;
                if (!signedOut)
                    return false;

                await db.RemovePushTokensOfGrantsAsync(grantIds, token);
                await db.SaveChangesAsync(token);
                return true;
            },
            standsWithoutCheck: signedOut => !signedOut,
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task RemovePushTokensAsync(Guid tenantId, Guid grantId, CancellationToken ct)
    {
        await using var db = await OpenForTenantAsync(tenantId, ct);
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.RemovePushTokensOfGrantsAsync([grantId], token);
                await db.SaveChangesAsync(token);
            },
            ct: ct);
    }

    /// <summary>
    /// A stored token with the replacements it was rotated into that a later rotation of it has not
    /// retired. <c>IsRetired</c> says that the token was itself a replacement retired before any use:
    /// what replaced it was rotated from another token.
    /// </summary>
    private sealed record RefreshTokenChain(
        DateTime? RevokedAt,
        Guid? ReplacedById,
        int GraceRedemptions,
        bool IsRetired,
        bool ReplacementIsSignedOut,
        IReadOnlyList<Replacement> Replacements)
    {
        /// <summary>
        /// Whether every replacement is on record and none was refreshed or signed out. A replacement
        /// that a version before <see cref="OAuthRefreshTokenEntity.RotatedFromId"/> stored is not on
        /// record, so a use of it would go unseen.
        /// </summary>
        public bool ReplacementsAreUnused => AreOnRecord && Replacements.All(r => r.RevokedAt is null);

        /// <summary>Whether every replacement is on record and signed out, so nobody holds a live one.</summary>
        public bool ReplacementsAreSignedOut => AreOnRecord && Replacements.All(r => r.IsSignedOut);

        private bool AreOnRecord => Replacements.Count == 1 + GraceRedemptions;
    }

    private sealed record Replacement(Guid Id, DateTime? RevokedAt, Guid? ReplacedById)
    {
        public bool IsSignedOut => RevokedAt is not null && ReplacedById is null;
    }

    private static RefreshTokenStanding Judge(RefreshTokenChain? chain, RefreshReuseGrace grace, DateTime now) =>
        chain switch
        {
            null => RefreshTokenStanding.SignedOut,
            { RevokedAt: null } => RefreshTokenStanding.Live,
            { ReplacedById: null } => RefreshTokenStanding.SignedOut,
            { IsRetired: true } => RefreshTokenStanding.Retired,
            { ReplacementsAreSignedOut: true } => RefreshTokenStanding.SignedOut,
            // Whoever signed one out may still hold the other, so the grant does not outlive this.
            _ when chain.Replacements.Any(r => r.IsSignedOut) => RefreshTokenStanding.Reused,
            _ when chain.RevokedAt < now - grace.Window => chain.ReplacementsAreUnused
                ? RefreshTokenStanding.AnswerLost
                : RefreshTokenStanding.Reused,
            { ReplacementIsSignedOut: true } => RefreshTokenStanding.SignedOut,
            _ when chain.GraceRedemptions < grace.Redemptions => RefreshTokenStanding.Concurrent,
            { ReplacementsAreUnused: true } => RefreshTokenStanding.AnswerLost,
            _ => RefreshTokenStanding.Reused,
        };

    /// <summary>
    /// <see cref="ReadChainAsync"/> with the token and then its replacements locked to the commit, so
    /// a replacement is not refreshed between the judgement and the write that follows from it. A
    /// token comes before its replacements in id order, the order a revocation of the grant's tokens
    /// saves them in.
    /// </summary>
    private static async Task<RefreshTokenChain?> LockChainAsync(NocturneDbContext db, Guid tokenId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM oauth_refresh_tokens WHERE id = {tokenId} FOR UPDATE", ct);
            var presented = await ReadChainAsync(db, tokenId, ct);
            if (presented?.ReplacedById is null)
                return presented;

            await db.Database.ExecuteSqlAsync(
                $"""
                SELECT 1 FROM oauth_refresh_tokens
                WHERE rotated_from_id = {tokenId}
                  AND grant_id = (SELECT grant_id FROM oauth_refresh_tokens WHERE id = {tokenId})
                ORDER BY id
                FOR UPDATE
                """, ct);
        }

        return await ReadChainAsync(db, tokenId, ct);
    }

    private static async Task<RefreshTokenChain?> ReadChainAsync(NocturneDbContext db, Guid tokenId, CancellationToken ct)
    {
        var presented = await db.OAuthRefreshTokens
            .Where(t => t.Id == tokenId)
            .Select(t => new
            {
                t.GrantId,
                t.RevokedAt,
                t.ReplacedById,
                t.GraceRedemptions,
                ReplacementOrigin = t.ReplacedBy!.RotatedFromId,
                ReplacementIsSignedOut = t.ReplacedBy != null
                    && t.ReplacedBy.RevokedAt != null && t.ReplacedBy.ReplacedById == null,
            })
            .FirstOrDefaultAsync(ct);
        if (presented is null)
            return null;

        var replacements = presented.ReplacedById is null
            ? []
            : await db.OAuthRefreshTokens
                .Where(t => t.GrantId == presented.GrantId && t.RotatedFromId == tokenId
                    && (t.ReplacedById == null || t.ReplacedBy!.RotatedFromId != tokenId))
                .Select(t => new Replacement(t.Id, t.RevokedAt, t.ReplacedById))
                .ToListAsync(ct);

        return new RefreshTokenChain(
            presented.RevokedAt,
            presented.ReplacedById,
            presented.GraceRedemptions,
            presented.ReplacementOrigin is { } origin && origin != tokenId,
            presented.ReplacementIsSignedOut,
            replacements);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Runs only over a unit of work, where the owner has staged the grants' revocation on the same
    /// context: the two save together, so no token is revoked under a grant that stays live, and the
    /// grants' <c>RevokedAt</c>, unsaved at this point, cannot be in the predicate. The token's own
    /// <c>RevokedAt</c> is, so a rotation that won meanwhile keeps its stamp. An expired token is left
    /// out, since <see cref="DeleteExpiredRefreshTokensAsync"/> may delete it before the save, which
    /// would fail the revocation of the grant. Tracked rows rather than a bulk update: the callers'
    /// tests run on the EF InMemory provider, which has no <c>ExecuteUpdate</c>.
    /// </remarks>
    public virtual async Task<int> RevokeRefreshTokensOfGrantsAsync(
        IReadOnlyCollection<Guid> grantIds, DateTime now, CancellationToken ct)
    {
        var db = (_unit ?? throw new InvalidOperationException(
            "The tokens of a grant are revoked on the unit of work that revokes the grant.")).Context;
        if (grantIds.Count == 0)
            return 0;

        var ids = grantIds.ToList();
        var tokens = await db.OAuthRefreshTokens
            .Where(t => ids.Contains(t.GrantId) && t.RevokedAt == null && t.ExpiresAt > now)
            .ToListAsync(ct);
        foreach (var token in tokens)
        {
            token.RevokedAt = now;
        }

        return tokens.Count;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Over a unit of work and by tracked rows, for the reasons <see cref="RevokeRefreshTokensOfGrantsAsync"/>
    /// gives. An update rather than a delete, so two revokes at once do not fail on a row the other removed.
    /// </remarks>
    public virtual async Task ExpireUnusedCodesOfGrantsAsync(IReadOnlyCollection<Guid> grantIds, DateTime now, CancellationToken ct)
    {
        var db = (_unit ?? throw new InvalidOperationException(
            "The codes of a grant are expired on the unit of work that changes the grant.")).Context;
        if (grantIds.Count == 0)
            return;

        var ids = grantIds.ToList();
        var codes = await db.OAuthAuthorizationCodes
            .Where(c => c.RedeemedAt == null && c.ExpiresAt > now
                && db.OAuthGrants.Any(g => ids.Contains(g.Id)
                    && g.ClientEntityId == c.ClientEntityId && g.SubjectId == c.SubjectId))
            .ToListAsync(ct);
        foreach (var code in codes)
        {
            code.ExpiresAt = now;
        }
    }

    /// <inheritdoc/>
    public virtual async Task<bool> UserCodeExistsAsync(string userCode, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.OAuthDeviceCodes.AnyAsync(d => d.UserCode == userCode, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> StoreDeviceCodeAsync(NewDeviceCode code, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = new OAuthDeviceCodeEntity
        {
            ClientId = code.ClientId,
            DeviceCodeHash = code.DeviceCodeHash,
            UserCode = code.UserCode,
            Scopes = code.Scopes.ToList(),
            ExpiresAt = code.ExpiresAt,
            Interval = code.Interval,
        };
        db.OAuthDeviceCodes.Add(entity);
        await SaveAsync(db, ct);
        return entity.Id;
    }

    /// <inheritdoc/>
    public virtual async Task<DeviceCodeRecord?> FindDeviceCodeByUserCodeAsync(string userCode, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return ToRecord(await lease.Context.OAuthDeviceCodes.AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserCode == userCode, ct));
    }

    /// <inheritdoc/>
    public virtual async Task<DeviceCodeRecord?> FindDeviceCodeAsync(string deviceCodeHash, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return ToRecord(await lease.Context.OAuthDeviceCodes.AsNoTracking()
            .FirstOrDefaultAsync(d => d.DeviceCodeHash == deviceCodeHash, ct));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement whose predicate is the pending state, so of two overlapping approvals one
    /// matches, and a code a rival poll's refusal deleted after it was read matches none.
    /// </remarks>
    public virtual async Task<bool> ApproveDeviceCodeAsync(
        Guid id, Guid subjectId, Guid grantId, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var approved = await lease.Context.OAuthDeviceCodes
            .Where(d => d.Id == id && d.ApprovedAt == null && d.DeniedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.ApprovedAt, now)
                .SetProperty(d => d.GrantId, grantId)
                .SetProperty(d => d.SubjectId, subjectId), ct);
        return approved == 1;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Conditional on the pending state, like <see cref="ApproveDeviceCodeAsync"/>.
    /// </remarks>
    public virtual async Task<bool> DenyDeviceCodeAsync(Guid id, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var denied = await lease.Context.OAuthDeviceCodes
            .Where(d => d.Id == id && d.ApprovedAt == null && d.DeniedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeniedAt, now), ct);
        return denied == 1;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement, so a code that a rival poll's refusal deleted after this poll read it is
    /// reported as <c>false</c> instead of throwing.
    /// </remarks>
    public virtual async Task<bool> RecordDevicePollAsync(Guid id, DateTime polledAt, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var stamped = await lease.Context.OAuthDeviceCodes
            .Where(d => d.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastPolledAt, polledAt), ct);
        return stamped == 1;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> BumpDeviceCodeIntervalAsync(Guid id, int by, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var bumped = await lease.Context.OAuthDeviceCodes
            .Where(d => d.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Interval, d => d.Interval + by), ct);
        return bumped == 1;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> TryRedeemDeviceCodeAsync(Guid id, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var claimed = await lease.Context.OAuthDeviceCodes
            .Where(d => d.Id == id && d.RedeemedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RedeemedAt, now), ct);
        return claimed == 1;
    }

    /// <inheritdoc/>
    public virtual async Task DeleteDeviceCodeAsync(Guid id, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        await lease.Context.OAuthDeviceCodes.Where(d => d.Id == id).ExecuteDeleteAsync(ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Pinned because the sweep runs from a hosted service, whose root-resolved factory reads as no
    /// tenant and under FORCE ROW LEVEL SECURITY would see none of the rows.
    /// </remarks>
    public virtual async Task<ExpiredCodeDeletion> DeleteExpiredCodesAsync(
        Guid tenantId, DateTime cutoff, CancellationToken ct)
    {
        await using var db = await OpenForTenantAsync(tenantId, ct);
        var deviceCodes = await db.OAuthDeviceCodes
            .Where(d => d.ExpiresAt < cutoff)
            .ExecuteDeleteAsync(ct);
        var authorizationCodes = await db.OAuthAuthorizationCodes
            .Where(c => c.ExpiresAt < cutoff)
            .ExecuteDeleteAsync(ct);
        return new ExpiredCodeDeletion(deviceCodes, authorizationCodes);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Pinned as <see cref="DeleteExpiredCodesAsync"/> is. It waits for no other transaction: a token that one
    /// holds is skipped, and so is its successor, whose delete would clear <c>replaced_by_id</c> of the held row.
    /// A later token of the chain may still go, which unlinks the expired one before it.
    /// </remarks>
    public virtual async Task<int> DeleteExpiredRefreshTokensAsync(
        Guid tenantId, DateTime cutoff, int batchSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        await using var db = await OpenForTenantAsync(tenantId, ct);
        if (!db.Database.IsNpgsql())
        {
            return await db.OAuthRefreshTokens
                .Where(t => t.ExpiresAt < cutoff)
                .OrderBy(t => t.ExpiresAt).ThenBy(t => t.Id)
                .Take(batchSize)
                .ExecuteDeleteAsync(ct);
        }

        return await db.Database.ExecuteSqlAsync(
            $"""
            WITH unheld AS (
                SELECT id FROM oauth_refresh_tokens
                WHERE tenant_id = {tenantId} AND expires_at < {cutoff}
                ORDER BY expires_at, id
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED)
            DELETE FROM oauth_refresh_tokens t USING unheld u
            WHERE t.id = u.id
              AND NOT EXISTS (SELECT 1 FROM oauth_refresh_tokens replaced
                              WHERE replaced.replaced_by_id = t.id
                                AND replaced.id NOT IN (SELECT id FROM unheld))
            """,
            ct);
    }

    private static IQueryable<OAuthRefreshTokenEntity> TokensWithGrant(NocturneDbContext db) =>
        db.OAuthRefreshTokens
            .AsNoTracking()
            .Include(t => t.Grant)
                .ThenInclude(g => g!.Client);

    private static OAuthRefreshTokenRecord? ToRecord(OAuthRefreshTokenEntity? token) =>
        token is null ? null : new OAuthRefreshTokenRecord(
            token.Id,
            token.TenantId,
            token.GrantId,
            token.ExpiresAt,
            token.RevokedAt,
            token.Grant is null ? null : new OAuthRefreshTokenGrant(
                token.Grant.Id,
                token.Grant.TenantId,
                token.Grant.SubjectId,
                token.Grant.Scopes,
                token.Grant.Client?.ClientId,
                token.Grant.LimitTo24Hours,
                token.Grant.IsRevoked,
                token.Grant.ExpiresAt));

    private static DeviceCodeRecord? ToRecord(OAuthDeviceCodeEntity? code) =>
        code is null ? null : new DeviceCodeRecord(
            code.Id,
            code.ClientId,
            code.UserCode,
            code.Scopes,
            code.ExpiresAt,
            code.ApprovedAt,
            code.DeniedAt,
            code.RedeemedAt,
            code.GrantId,
            code.SubjectId,
            code.Interval,
            code.LastPolledAt);
}
