using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.AppPush;

/// <summary>The person and the grant a caller acts under. A caller reaches only the tokens of both.</summary>
public readonly record struct AppPushOwner(Guid SubjectId, Guid GrantId);

/// <summary>What a registration came to.</summary>
public enum AppPushTokenOutcome
{
    Registered,

    /// <summary>The caller has no registration of the id it named.</summary>
    NotFound,

    /// <summary>The app id is not in <see cref="AppPushOptions.AllowedAppIds"/>.</summary>
    AppNotAllowed,

    /// <summary>The grant holds <see cref="AppPushTokens.MaxPerGrantAndKind"/> tokens of the kind already.</summary>
    LimitReached,

    /// <summary>The grant ended after the request was let in.</summary>
    GrantEnded,
}

/// <summary>The push tokens with which apps let a server refresh a part of them, such as their widgets.</summary>
/// <remarks>
/// A token of one kind belongs to the last grant that registered it. One that comes again under another grant is deleted and
/// inserted anew, so no id, time or install of the earlier owner passes to the new one.
/// </remarks>
public sealed class AppPushTokens(
    INocturneDbContextFactory contexts, IOptionsMonitor<AppPushOptions> options, TimeProvider time)
{
    /// <summary>
    /// A person has one grant for an app on all their phones, and each phone can hold more than one token of a kind. Each
    /// kind has room of its own, so tokens that come and go do not take the room of the others.
    /// </summary>
    public const int MaxPerGrantAndKind = 20;

    private const int TokenLockClass = 0x4E47_5754;

    /// <summary>Whether this server sends pushes. Nothing sends them yet.</summary>
    public static bool CanSend => false;

    /// <summary>The caller's registrations, the last registered first.</summary>
    public async Task<IReadOnlyList<AppPushTokenDto>> GetAsync(AppPushOwner owner, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.AppPushTokens.AsNoTracking()
            .Where(t => t.SubjectId == owner.SubjectId && t.GrantId == owner.GrantId)
            .OrderByDescending(t => t.LastRegisteredAt).ThenBy(t => t.Id)
            .Select(t => new AppPushTokenDto
            {
                Id = t.Id,
                Kind = t.Kind,
                InstallId = t.InstallId,
                AppId = t.AppId,
                Environment = t.Environment,
                CreatedAt = t.CreatedAt,
                LastRegisteredAt = t.LastRegisteredAt,
            })
            .ToListAsync(ct);
    }

    /// <summary>
    /// Registers the token of <paramref name="request"/> under <paramref name="owner"/>, or puts it in the place of the
    /// caller's registration <paramref name="replaces"/>, of the same kind.
    /// </summary>
    public async Task<(AppPushTokenOutcome Outcome, AppPushTokenDto? Token)> RegisterAsync(
        AppPushOwner owner, AppPushTokenRequest request, Guid? replaces, CancellationToken ct)
    {
        if (!options.CurrentValue.AllowedAppIds.Contains(request.AppId, StringComparer.Ordinal))
            return (AppPushTokenOutcome.AppNotAllowed, null);

        var hash = CredentialHash.PushToken(request.Token);
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync<(AppPushTokenOutcome, AppPushTokenDto?)>(async token =>
        {
            // The grant's row orders the registrations of one grant, so the count holds, and orders them against its revocation.
            if (!await HoldGrantAsync(db, owner, token))
                return (AppPushTokenOutcome.GrantEnded, null);

            // Two grants can register a token that has no row to lock yet.
            await db.LockForTransactionAsync(TokenLockClass, $"{db.TenantId}|{request.Kind}|{hash}", token);
            var rows = await db.AppPushTokens
                .FromSql($"""
                    SELECT * FROM app_push_tokens
                    WHERE kind = {request.Kind} AND (token_hash = {hash} OR id = {replaces ?? Guid.Empty}) ORDER BY id FOR UPDATE
                    """)
                .ToListAsync(token);
            var held = rows.Find(t => t.TokenHash == hash);
            var row = rows.Find(t => IsOf(t, owner) && (replaces is { } id ? t.Id == id : t.TokenHash == hash));
            if (row is null && replaces is not null)
                return (AppPushTokenOutcome.NotFound, null);

            if (row is null && await db.AppPushTokens.CountAsync(t => t.GrantId == owner.GrantId && t.Kind == request.Kind, token) >= MaxPerGrantAndKind)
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
                    Kind = request.Kind,
                    CreatedAt = now,
                };
                db.AppPushTokens.Add(row);
            }

            row.InstallId = request.InstallId;
            row.Token = request.Token.ToLowerInvariant();
            row.TokenHash = hash;
            row.Environment = request.Environment;
            row.AppId = request.AppId;
            row.LastRegisteredAt = now;
            await db.SaveChangesAsync(token);
            return (AppPushTokenOutcome.Registered, ToDto(row));
        }, ct: ct);
    }

    /// <summary>Deletes the caller's registration <paramref name="id"/>. False when it has none of that id.</summary>
    public async Task<bool> RemoveAsync(AppPushOwner owner, Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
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
        }, ct: ct);
    }

    private static bool IsOf(AppPushTokenEntity row, AppPushOwner owner) =>
        row.SubjectId == owner.SubjectId && row.GrantId == owner.GrantId;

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

    private static AppPushTokenDto ToDto(AppPushTokenEntity row) => new()
    {
        Id = row.Id,
        Kind = row.Kind,
        InstallId = row.InstallId,
        AppId = row.AppId,
        Environment = row.Environment,
        CreatedAt = row.CreatedAt,
        LastRegisteredAt = row.LastRegisteredAt,
    };
}
