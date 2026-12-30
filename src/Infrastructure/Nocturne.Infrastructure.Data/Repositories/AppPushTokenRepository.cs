using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <inheritdoc cref="IAppPushTokenRepository"/>
public class AppPushTokenRepository(
    INocturneDbContextFactory contexts, IOAuthTokenRevocationCache signedOut, TimeProvider time) : IAppPushTokenRepository
{
    private const int TokenLockClass = 0x4E47_5054;

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppPushTokenRecord>> GetAsync(AppPushOwner owner, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.AppPushTokens.AsNoTracking()
            .Where(t => t.SubjectId == owner.SubjectId && t.GrantId == owner.GrantId)
            .OrderByDescending(t => t.LastRegisteredAt).ThenBy(t => t.Id)
            .Select(t => new AppPushTokenRecord(t.Id, t.Kind, t.InstallId, t.AppId, t.Environment, t.CreatedAt, t.LastRegisteredAt))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<(AppPushTokenOutcome Outcome, AppPushTokenRecord? Token)> RegisterAsync(
        AppPushOwner owner, AppPushSignIn signIn, AppPushTokenWrite write, Guid? replaces, int maxPerKind, CancellationToken ct = default)
    {
        var hash = CredentialHash.PushToken(write.Token);
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync<(AppPushTokenOutcome, AppPushTokenRecord?)>(async token =>
        {
            await db.LockSubjectRowSharedAsync(owner.SubjectId, token);
            // The grant's row orders the registrations of one grant, so the count holds, and orders them against its revocation.
            if (!await HoldGrantAsync(db, owner, token) || await SignedOutSinceAsync(db, owner.GrantId, signIn, token))
                return (AppPushTokenOutcome.GrantEnded, null);

            // Two grants can register a token that has no row to lock yet.
            await db.LockForTransactionAsync(TokenLockClass, $"{db.TenantId}|{write.Kind}|{hash}", token);
            var rows = await db.AppPushTokens
                .FromSql($"""
                    SELECT * FROM app_push_tokens
                    WHERE kind = {write.Kind} AND (token_hash = {hash} OR id = {replaces ?? Guid.Empty}) ORDER BY id FOR UPDATE
                    """)
                .ToListAsync(token);
            var held = rows.Find(t => t.TokenHash == hash);
            var row = rows.Find(t => t.SubjectId == owner.SubjectId && t.GrantId == owner.GrantId
                && (replaces is { } id ? t.Id == id : t.TokenHash == hash));
            if (row is null && replaces is not null)
                return (AppPushTokenOutcome.NotFound, null);

            if (row is null
                && await db.AppPushTokens.CountAsync(t => t.GrantId == owner.GrantId && t.Kind == write.Kind, token) >= maxPerKind)
                return (AppPushTokenOutcome.LimitReached, null);

            if (held is not null && held != row)
                db.AppPushTokens.Remove(held);

            var now = time.GetUtcNow().UtcDateTime;
            if (row is null)
            {
                row = new AppPushTokenEntity
                {
                    Id = Guid.CreateVersion7(),
                    SubjectId = owner.SubjectId,
                    GrantId = owner.GrantId,
                    Kind = write.Kind,
                    CreatedAt = now,
                };
                db.AppPushTokens.Add(row);
            }

            // The gap is the token's, so it moves with the token from the row that held it. The time of a reading that
            // another person was shown does not.
            if (row.TokenHash != hash)
                (row.LastPushedReadingAt, row.LastPushAt) = (null, held?.LastPushAt);
            row.InstallId = write.InstallId;
            row.Token = write.Token.ToLowerInvariant();
            row.TokenHash = hash;
            row.Environment = write.Environment;
            row.AppId = write.AppId;
            row.LastRegisteredAt = now;
            await db.SaveChangesAsync(token);
            return (AppPushTokenOutcome.Registered,
                new AppPushTokenRecord(row.Id, row.Kind, row.InstallId, row.AppId, row.Environment, row.CreatedAt, row.LastRegisteredAt));
        }, ct: ct);
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(AppPushOwner owner, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                var row = await db.AppPushTokens
                    .FromSql($"""
                        SELECT * FROM app_push_tokens
                        WHERE id = {id} AND subject_id = {owner.SubjectId} AND grant_id = {owner.GrantId} FOR UPDATE
                        """)
                    .SingleOrDefaultAsync(token);
                if (row is null)
                    return false;

                db.AppPushTokens.Remove(row);
                await db.SaveChangesAsync(token);
                return true;
            },
            verifySucceeded: async (removed, token) => removed && !await db.AppPushTokens.AnyAsync(t => t.Id == id, token),
            ct: ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppPushTarget>> GetOfSignedInAppsAsync(
        string kind, DateTime registeredAfter, DateTime now, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var signedIn = SignedInApps(db, now);
        return await db.AppPushTokens.AsNoTracking()
            .Where(t => t.Kind == kind && t.LastRegisteredAt > registeredAfter && db.Tenants.Any(s => s.Id == t.TenantId && s.IsActive))
            .Join(signedIn, t => new { Id = t.GrantId, t.SubjectId }, g => new { g.Id, g.SubjectId }, (t, g) => new { t, g.Scopes })
            .OrderBy(row => row.t.Id)
            .Select(row => new AppPushTarget
            {
                Id = row.t.Id,
                Owner = new AppPushOwner(row.t.SubjectId, row.t.GrantId),
                Token = row.t.Token,
                Environment = row.t.Environment,
                AppId = row.t.AppId,
                LastPushedReadingAt = row.t.LastPushedReadingAt,
                LastPushAt = row.t.LastPushAt,
                GrantScopes = row.Scopes,
            })
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<bool> ClaimPushAsync(
        AppPushTarget target, DateTime readingAt, DateTime now, TimeSpan minimumGap, CancellationToken ct = default)
    {
        var hash = CredentialHash.PushToken(target.Token);
        var before = now - minimumGap;
        await using var db = await contexts.CreateAsync(ct);
        return await db.AppPushTokens
            .Where(t => t.Id == target.Id && t.TokenHash == hash && t.Environment == target.Environment && t.AppId == target.AppId
                && (t.LastPushAt == null || t.LastPushAt <= before)
                && (t.LastPushedReadingAt == null || t.LastPushedReadingAt < readingAt))
            .ExecuteUpdateAsync(
                set => set.SetProperty(t => t.LastPushAt, now).SetProperty(t => t.LastPushedReadingAt, readingAt), ct) == 1;
    }

    /// <inheritdoc />
    public async Task GiveBackPushAsync(
        AppPushTarget target, DateTime readingAt, DateTime claimedAt, CancellationToken ct = default)
    {
        var hash = CredentialHash.PushToken(target.Token);
        await using var db = await contexts.CreateAsync(ct);
        await db.AppPushTokens
            .Where(t => t.Id == target.Id && t.TokenHash == hash && t.LastPushAt == claimedAt && t.LastPushedReadingAt == readingAt)
            .ExecuteUpdateAsync(
                set => set.SetProperty(t => t.LastPushAt, target.LastPushAt)
                    .SetProperty(t => t.LastPushedReadingAt, target.LastPushedReadingAt), ct);
    }

    /// <inheritdoc />
    public async Task<bool> RemoveDeadAsync(AppPushTarget target, DateTime deadSince, CancellationToken ct = default)
    {
        var hash = CredentialHash.PushToken(target.Token);
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                // The lock waits for a registration of the same token, and the row is then read as that left it.
                var dead = await db.AppPushTokens
                    .FromSql($"""
                        SELECT * FROM app_push_tokens
                        WHERE id = {target.Id} AND token_hash = {hash} AND last_registered_at <= {deadSince} FOR UPDATE
                        """)
                    .ToListAsync(token);
                db.StagePushTokenRemoval(dead);
                await db.SaveChangesAsync(token);
                return dead.Count > 0;
            },
            ct: ct);
    }

    /// <inheritdoc />
    public async Task<int> RemoveUnusedAsync(DateTime cutoff, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                // The lock waits for a registration of the same token, and the row is then read as that left it.
                var unused = await db.AppPushTokens
                    .FromSql($"SELECT * FROM app_push_tokens WHERE last_registered_at <= {cutoff} ORDER BY id FOR UPDATE")
                    .ToListAsync(token);
                db.StagePushTokenRemoval(unused);
                await db.SaveChangesAsync(token);
                return unused.Count;
            },
            ct: ct);
    }

    /// <summary>
    /// The grants of connected apps that are live and still hold a refresh token. An app that signed out everywhere has
    /// none, though its grant stays.
    /// </summary>
    private static IQueryable<OAuthGrantEntity> SignedInApps(NocturneDbContext db, DateTime now) =>
        db.OAuthGrants.AsNoTracking().Where(g =>
            g.GrantType == OAuthGrantTypes.App && g.RevokedAt == null && (g.ExpiresAt == null || g.ExpiresAt > now)
            && db.OAuthRefreshTokens.Any(r => r.GrantId == g.Id && r.RevokedAt == null && r.ExpiresAt > now));

    /// <summary>
    /// Whether <paramref name="signIn"/> can be the access token of a phone that signed out. It works on for some minutes
    /// after a sign-out with the refresh token, and nothing says which refresh token it came with. So each one that is
    /// older than the last sign-out of the grant is refused, and an app that is signed in refreshes and registers again.
    /// </summary>
    private async Task<bool> SignedOutSinceAsync(NocturneDbContext db, Guid grantId, AppPushSignIn signIn, CancellationToken ct)
    {
        var issuedAt = signIn.IssuedAt.UtcDateTime;
        return await db.OAuthRefreshTokens.AnyAsync(
                r => r.GrantId == grantId && r.ReplacedById == null && r.RevokedAt >= issuedAt, ct)
            || (signIn.JwtId is { } jti && await signedOut.IsRevokedAsync(jti, ct));
    }

    private async Task<bool> HoldGrantAsync(NocturneDbContext db, AppPushOwner owner, CancellationToken ct)
    {
        await db.HoldGrantsAsync([owner.GrantId], ct);
        return await SignedInApps(db, time.GetUtcNow().UtcDateTime)
            .AnyAsync(g => g.Id == owner.GrantId && g.SubjectId == owner.SubjectId, ct);
    }
}
