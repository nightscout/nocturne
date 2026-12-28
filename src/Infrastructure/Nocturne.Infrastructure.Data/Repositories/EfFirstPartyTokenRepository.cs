using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Demo;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// EF Core implementation of <see cref="IFirstPartyTokenRepository"/> for first-party refresh tokens.
/// </summary>
public class EfFirstPartyTokenRepository : IFirstPartyTokenRepository
{
    private readonly INocturneDbContextFactory _contexts;

    /// <summary>
    /// Initializes a new instance of the <see cref="EfFirstPartyTokenRepository"/> class.
    /// </summary>
    public EfFirstPartyTokenRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <inheritdoc />
    public async Task CreateAsync(RefreshTokenRecord record, SignInProof? proof = null, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.ExecuteInTransactionAsync<object?>(
            async token =>
            {
                var isDemoSubject = await db.LockSubjectRowSharedReadingDemoAsync(record.SubjectId, token);
                if (proof is not null)
                    await RequireHeldAsync(db, record.SubjectId, proof, token);
                await AddAsync(db, record, isDemoSubject, token);
                await db.SaveChangesAsync(token);
                return null;
            },
            verifySucceeded: (_, token) => db.RefreshTokens.AnyAsync(t => t.Id == record.Id, token),
            ct: ct);
    }

    /// <summary>
    /// Refuses a proof the subject no longer holds all of. Read after the subject's row is locked, so what an end
    /// of the sessions removed in its own transaction is seen as gone (<see cref="MembershipLock"/>).
    /// </summary>
    private static async Task RequireHeldAsync(
        NocturneDbContext db, Guid subjectId, SignInProof proof, CancellationToken ct)
    {
        var primaryHeld = proof.Primary switch
        {
            SignInFactor.Passkey { CredentialId: var id } =>
                await db.PasskeyCredentials.AnyAsync(p => p.Id == id && p.SubjectId == subjectId, ct),
            SignInFactor.OidcIdentity { IdentityId: var id } =>
                await db.SubjectOidcIdentities.AnyAsync(i => i.Id == id && i.SubjectId == subjectId, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(proof)),
        };
        if (!primaryHeld
            || (proof.AuthenticatorId is { } authenticatorId
                && !await db.TotpCredentials.AnyAsync(c => c.Id == authenticatorId && c.SubjectId == subjectId, ct)))
            throw new SignInProofEndedException(subjectId, onlyTrustedDevice: false);

        if (proof.TrustedDeviceTokenHash is { } tokenHash
            && !await db.TrustedDevices.AnyAsync(d => d.TokenHash == tokenHash && d.SubjectId == subjectId, ct))
            throw new SignInProofEndedException(subjectId, onlyTrustedDevice: true);
    }

    private static async Task AddAsync(
        NocturneDbContext db, RefreshTokenRecord record, bool isDemoSubject, CancellationToken ct)
    {
        // A demo tenant's visitor account is shared: anyone can obtain a session for it without
        // signing up, and GET /api/v4/account/sessions lists every session for the subject —
        // including IpAddress — to any member of it. Recording the caller's address would show
        // each visitor where everyone else currently using the demo connects from, and let them
        // revoke each other.
        //
        // Enforced here rather than at the callers because there are several and they do not
        // agree: the sign-in endpoints pass no address deliberately, but rotation carries the old
        // row's values forward and POST /api/auth/oidc/refresh is [AllowAnonymous], so the web
        // app's first automatic token refresh put the real client address back within one
        // access-token lifetime of any visit. Scrubbing at the single row-creating sink means no
        // path can repopulate them, including one added later.
        if (isDemoSubject)
            await TrimDemoSessionsAsync(db, record.SubjectId, ct);

        var entity = new RefreshTokenEntity
        {
            Id = record.Id,
            TokenHash = record.TokenHash,
            SubjectId = record.SubjectId,
            OidcSessionId = record.OidcSessionId,
            DeviceDescription = record.DeviceDescription,
            IpAddress = isDemoSubject ? null : record.IpAddress,
            UserAgent = isDemoSubject ? null : record.UserAgent,
            IssuedAt = record.IssuedAt,
            ExpiresAt = record.ExpiresAt,
            LoginCodeId = record.LoginCodeId,
        };

        db.RefreshTokens.Add(entity);
    }

    /// <summary>
    /// Drops the demo subject's dead and surplus session rows, leaving room for the caller to add
    /// one without exceeding <see cref="DemoSessionLimits.MaxLiveSessions"/>.
    /// </summary>
    /// <remarks>
    /// Here rather than only on the sign-in path because the sign-in path is not the only one that
    /// writes a row. <c>POST /api/auth/oidc/refresh</c> is anonymous, carries no rate limit, and
    /// rotates a row per call — so a visitor who signs in once and then loops refresh never touches
    /// the sign-in trim again, and the table grows without bound on an account anyone can obtain
    /// without signing up. Deletes rather than revokes: a revoked row still occupies the table.
    /// <para>
    /// Expired and revoked rows go first, so a live session is only displaced once there is nothing
    /// dead left to clear. A row rotated inside <see cref="RefreshTokenRotation.GracePeriod"/> is
    /// kept: it is how a request still carrying it finds the successor to replay. An older one goes, so a
    /// visitor whose lost answer is older starts a new session. So the rows a
    /// visitor looping refresh holds are bounded by that window rather than by the cap. Concurrent
    /// callers can each observe a count under the cap and each insert, so the true ceiling is the
    /// cap plus the number of simultaneous writers: bounded, which is the property being bought
    /// here. A surplus row another transaction holds is left for the next caller
    /// (<see cref="MembershipLock"/>).
    /// </para>
    /// </remarks>
    private static async Task TrimDemoSessionsAsync(NocturneDbContext db, Guid subjectId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        // Ordered newest-first with a tiebreaker, so "which rows are surplus" does not depend on
        // how the provider breaks ties between rows issued in the same instant — which visitors
        // arriving together routinely are.
        var replayableSince = now - RefreshTokenRotation.GracePeriod;
        var rows = await db.RefreshTokens
            .Where(t => t.SubjectId == subjectId)
            .OrderByDescending(t => t.IssuedAt)
            .ThenByDescending(t => t.Id)
            .Select(t => new
            {
                t.Id,
                IsDead = t.RevokedAt != null || t.ExpiresAt <= now,
                IsReplayable = t.ReplacedByTokenId != null && t.RevokedAt > replayableSince && t.ExpiresAt > now,
            })
            .ToListAsync(ct);

        var doomed = rows.Where(r => r.IsDead && !r.IsReplayable).Select(r => r.Id).ToList();

        // Only what is still live counts against the cap, and one slot is left for the row the
        // caller is about to add.
        doomed.AddRange(rows
            .Where(r => !r.IsDead)
            .Skip(DemoSessionLimits.MaxLiveSessions - 1)
            .Select(r => r.Id));

        if (doomed.Count == 0)
            return;

        // A set-based delete rather than tracked removals: visitors arriving together read the same
        // surplus, and a tracked delete that finds its row already gone fails the whole save with
        // DbUpdateConcurrencyException. Here the later caller deletes nothing and carries on.
        if (!db.Database.IsNpgsql())
        {
            await db.RefreshTokens.Where(t => doomed.Contains(t.Id)).ExecuteDeleteAsync(ct);
            return;
        }

        await db.Database.ExecuteSqlAsync(
            $"""
            WITH unheld AS (
                SELECT id FROM refresh_tokens WHERE id = ANY({doomed.ToArray()}) FOR UPDATE SKIP LOCKED)
            DELETE FROM refresh_tokens t USING unheld u WHERE t.id = u.id
            """,
            ct);
    }

    /// <inheritdoc />
    public async Task<RefreshTokenRecord?> FindByHashAsync(string tokenHash, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entity = await db.RefreshTokens
            .AsNoTracking()
            .Where(t => t.TokenHash == tokenHash)
            .FirstOrDefaultAsync(ct);

        if (entity is null)
            return null;

        return ToRecord(entity);
    }

    /// <inheritdoc />
    public async Task<RefreshTokenStanding> RedeemSessionTokenAsync(
        Guid tokenId,
        RefreshTokenRecord successor,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);

        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                var isDemoSubject = await db.LockSubjectRowSharedReadingDemoAsync(successor.SubjectId, token);
                var now = DateTime.UtcNow;

                var presented = await LockTokenAsync(db, tokenId, token);
                var replacement = presented?.ReplacedByTokenId is { } replacementId
                    ? await LockTokenAsync(db, replacementId, token)
                    : null;
                var standing = Judge(presented, replacement, now);
                if (standing is not (RefreshTokenStanding.Live or RefreshTokenStanding.AnswerLost))
                    return standing;

                if (replacement is not null)
                    await ReplaceAsync(db, replacement.Id, successor.Id, RetiredReason, now, token);
                await ReplaceAsync(db, tokenId, successor.Id, RotatedReason, now, token);

                await AddAsync(db, successor, isDemoSubject, token);
                await db.SaveChangesAsync(token);
                return standing;
            },
            verifySucceeded: async (_, token) => await db.RefreshTokens.AnyAsync(t => t.Id == successor.Id, token),
            ct: ct);
    }

    private const string RotatedReason = "Rotated";

    /// <summary>
    /// Marks a replacement that a later redemption of its origin superseded unused. Its
    /// <see cref="RefreshTokenEntity.ReplacedByTokenId"/> is set as a rotation sets it, so only this
    /// reason tells the two apart.
    /// </summary>
    private const string RetiredReason = "Retired unused";

    private static RefreshTokenStanding Judge(
        RefreshTokenEntity? presented, RefreshTokenEntity? replacement, DateTime now) =>
        presented switch
        {
            null => RefreshTokenStanding.SignedOut,
            { RevokedAt: null } => RefreshTokenStanding.Live,
            { ReplacedByTokenId: null } => RefreshTokenStanding.SignedOut,
            { RevokedReason: RetiredReason } => RefreshTokenStanding.Retired,
            _ when replacement is { RevokedAt: not null, ReplacedByTokenId: null } => RefreshTokenStanding.SignedOut,
            _ when presented.RevokedAt > now - RefreshTokenRotation.GracePeriod => RefreshTokenStanding.Concurrent,
            _ when replacement is { RevokedAt: null, LastUsedAt: null } => RefreshTokenStanding.AnswerLost,
            _ => RefreshTokenStanding.Reused,
        };

    /// <summary>
    /// The row as it stands once no other transaction holds it, held to the commit, so a replacement is
    /// not refreshed between the judgement and the write that follows from it.
    /// </summary>
    private static async Task<RefreshTokenEntity?> LockTokenAsync(NocturneDbContext db, Guid tokenId, CancellationToken ct)
    {
        var row = db.Database.IsNpgsql()
            ? db.RefreshTokens.FromSql($"SELECT * FROM refresh_tokens WHERE id = {tokenId} FOR UPDATE")
            : db.RefreshTokens.Where(t => t.Id == tokenId);
        return (await row.AsNoTracking().ToListAsync(ct)).SingleOrDefault();
    }

    private static Task<int> ReplaceAsync(
        NocturneDbContext db, Guid tokenId, Guid successorId, string reason, DateTime now, CancellationToken ct) =>
        db.RefreshTokens
            .Where(t => t.Id == tokenId)
            .ExecuteUpdateAsync(
                s =>
                {
                    s.SetProperty(t => t.RevokedAt, now)
                        .SetProperty(t => t.RevokedReason, reason)
                        .SetProperty(t => t.ReplacedByTokenId, (Guid?)successorId)
                        .SetProperty(t => t.UpdatedAt, now);
                    // A redemption is a use, and never reaches UpdateLastUsedAsync.
                    if (reason == RotatedReason)
                        s.SetProperty(t => t.LastUsedAt, now);
                },
                ct);

    /// <inheritdoc />
    public Task<int> RevokeAllForSubjectAsync(
        Guid subjectId,
        string reason,
        CancellationToken ct = default) =>
        RevokeLiveAsync(subjectId, reason, _ => true, ct);

    /// <summary>
    /// Marks every active token of the subject revoked on <paramref name="db"/>, unsaved, so a
    /// caller can commit the revocation with its own writes. Holds the subject's row
    /// (<see cref="MembershipLock"/>), so the caller has not taken it shared.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    internal static Task<int> StageRevokeAllForSubjectAsync(
        NocturneDbContext db, Guid subjectId, string reason, CancellationToken ct) =>
        StageRevokeAsync(db, subjectId, reason, _ => true, ct);

    private static async Task<int> StageRevokeAsync(
        NocturneDbContext db, Guid subjectId, string reason, Func<RefreshTokenEntity, bool> ends, CancellationToken ct)
    {
        await db.LockSubjectRowAsync(subjectId, ct);

        // Locked as they are read, so the prune or a demo sign-in's trim, which take no lock on the
        // subject, cannot delete one before the save, which would fail it.
        var unrevoked = db.Database.IsNpgsql()
            ? db.RefreshTokens.FromSql(
                $"SELECT * FROM refresh_tokens WHERE subject_id = {subjectId} AND revoked_at IS NULL FOR UPDATE")
            : db.RefreshTokens.Where(t => t.SubjectId == subjectId && t.RevokedAt == null);
        var live = await unrevoked.ToListAsync(ct);

        var now = DateTime.UtcNow;
        var ended = live.Where(ends).ToList();
        foreach (var token in ended)
        {
            token.RevokedAt = now;
            token.RevokedReason = reason;
        }

        return ended.Count;
    }

    private async Task<int> RevokeLiveAsync(
        Guid subjectId, string reason, Func<RefreshTokenEntity, bool> ends, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var revoked = await StageRevokeAsync(db, subjectId, reason, ends, token);
                await db.SaveChangesAsync(token);
                return revoked;
            },
            standsWithoutCheck: revoked => revoked == 0,
            ct: ct);
    }

    /// <inheritdoc />
    public Task<int> RevokeSessionForSubjectAsync(
        Guid subjectId,
        string sessionId,
        string reason,
        CancellationToken ct = default) =>
        RevokeLiveAsync(subjectId, reason, RefreshTokenEntity.InSession(sessionId).Compile(), ct);

    /// <inheritdoc />
    public async Task<EndedElsewhere> EndOthersForSubjectAsync(
        Guid subjectId,
        string currentSessionId,
        string? keepDeviceTokenHash,
        string reason,
        CancellationToken ct = default)
    {
        var isCurrent = RefreshTokenEntity.InSession(currentSessionId).Compile();
        await using var db = await _contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var revoked = await StageRevokeAsync(db, subjectId, reason, t => !isCurrent(t), token);
                await db.SaveChangesAsync(token);
                var untrusted = await db.TrustedDevices
                    .Where(d => d.SubjectId == subjectId
                        && (keepDeviceTokenHash == null || d.TokenHash != keepDeviceTokenHash))
                    .ExecuteDeleteAsync(token);
                return new EndedElsewhere(revoked, untrusted);
            },
            standsWithoutCheck: ended => ended is { Tokens: 0, TrustedDevices: 0 },
            ct: ct);
    }

    /// <inheritdoc />
    public async Task UpdateLastUsedAsync(string tokenHash, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.RefreshTokens
            .Where(t => t.TokenHash == tokenHash)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(t => t.LastUsedAt, DateTime.UtcNow)
                    .SetProperty(t => t.UpdatedAt, DateTime.UtcNow),
                ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// On a platform context, so with no subject pinned the rows of every subject are in reach. A row
    /// another transaction holds is skipped and left for the next prune, so a prune waits for no
    /// session's writer.
    /// </remarks>
    public async Task<int> PruneExpiredAsync(DateTime cutoff, int batchSize, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.Database.ExecuteSqlAsync(
            $"""
            WITH unheld AS (
                SELECT t.id FROM refresh_tokens t
                WHERE t.expires_at < {cutoff}
                  AND (EXISTS (SELECT 1 FROM subjects s WHERE s.id = t.subject_id AND s.last_login_at IS NOT NULL)
                       OR EXISTS (SELECT 1 FROM refresh_tokens newer WHERE newer.subject_id = t.subject_id
                                    AND (newer.expires_at, newer.id) > (t.expires_at, t.id)))
                ORDER BY t.expires_at
                LIMIT {batchSize}
                FOR UPDATE OF t SKIP LOCKED)
            DELETE FROM refresh_tokens t USING unheld u WHERE t.id = u.id
            """,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>Reaches and skips rows as <see cref="PruneExpiredAsync"/> does.</remarks>
    public async Task<int> ClearExpiredClientDetailsAsync(DateTime cutoff, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.Database.ExecuteSqlAsync(
            $"""
            WITH unheld AS (
                SELECT id FROM refresh_tokens
                WHERE expires_at < {cutoff}
                  AND (ip_address IS NOT NULL OR user_agent IS NOT NULL OR device_description IS NOT NULL)
                FOR UPDATE SKIP LOCKED)
            UPDATE refresh_tokens t
                SET ip_address = NULL, user_agent = NULL, device_description = NULL, updated_at = now()
            FROM unheld u WHERE t.id = u.id
            """,
            ct);
    }

    /// <inheritdoc />
    public async Task<List<RefreshTokenInfo>> GetActiveSessionsAsync(
        Guid subjectId,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.RefreshTokens
            .AsNoTracking()
            .Where(t => t.SubjectId == subjectId && t.RevokedAt == null && t.ExpiresAt > DateTime.UtcNow)
            .OrderByDescending(t => t.LastUsedAt ?? t.IssuedAt)
            .Select(t => new RefreshTokenInfo
            {
                Id = t.Id,
                OidcSessionId = t.OidcSessionId,
                DeviceDescription = t.DeviceDescription,
                IpAddress = t.IpAddress,
                IssuedAt = t.IssuedAt,
                LastUsedAt = t.LastUsedAt,
                ExpiresAt = t.ExpiresAt,
                IsCurrent = false
            })
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<bool> HasLiveSessionAsync(
        Guid subjectId, string sessionId, DateTime now, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateForSubjectAsync(subjectId, ct);
        return await db.RefreshTokens
            .Where(t => t.SubjectId == subjectId && t.RevokedAt == null && t.ExpiresAt > now)
            .Where(RefreshTokenEntity.InSession(sessionId))
            .AnyAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// On a platform context, as the demo reset that retires the visitor ran it before the move:
    /// the table carries no tenant, and with no subject pinned every row of the subject is in reach.
    /// </remarks>
    public async Task<int> DeleteAllForSubjectAsync(Guid subjectId, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.LockSubjectRowAsync(subjectId, token);
                return await db.RefreshTokens
                    .Where(t => t.SubjectId == subjectId)
                    .ExecuteDeleteAsync(token);
            },
            ct: ct);
    }

    private static RefreshTokenRecord ToRecord(RefreshTokenEntity entity) =>
        new(
            Id: entity.Id,
            TokenHash: entity.TokenHash,
            SubjectId: entity.SubjectId,
            OidcSessionId: entity.OidcSessionId,
            DeviceDescription: entity.DeviceDescription,
            IpAddress: entity.IpAddress,
            UserAgent: entity.UserAgent,
            IssuedAt: entity.IssuedAt,
            ExpiresAt: entity.ExpiresAt,
            RevokedAt: entity.RevokedAt,
            RevokedReason: entity.RevokedReason,
            ReplacedByTokenId: entity.ReplacedByTokenId,
            LastUsedAt: entity.LastUsedAt,
            LoginCodeId: entity.LoginCodeId);
}
