using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <inheritdoc cref="IAppPushTokenRepository"/>
public class AppPushTokenRepository(INocturneDbContextFactory contexts, TimeProvider time) : IAppPushTokenRepository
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
        AppPushOwner owner, AppPushTokenWrite write, Guid? replaces, int maxPerKind, CancellationToken ct = default)
    {
        var hash = CredentialHash.PushToken(write.Token);
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync<(AppPushTokenOutcome, AppPushTokenRecord?)>(async token =>
        {
            await db.LockSubjectRowSharedAsync(owner.SubjectId, token);
            // The grant's row orders the registrations of one grant, so the count holds, and orders them against its revocation.
            if (!await HoldGrantAsync(db, owner, token))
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

            // No push went to the new token yet.
            if (row.TokenHash != hash)
                row.LastPushedReadingAt = null;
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

    private async Task<bool> HoldGrantAsync(NocturneDbContext db, AppPushOwner owner, CancellationToken ct)
    {
        var grant = await db.OAuthGrants
            .FromSql($"SELECT * FROM oauth_grants WHERE id = {owner.GrantId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        return grant is { GrantType: OAuthGrantTypes.App, RevokedAt: null }
            && grant.SubjectId == owner.SubjectId
            && !(grant.ExpiresAt <= time.GetUtcNow().UtcDateTime);
    }
}
