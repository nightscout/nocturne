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

namespace Nocturne.API.Services.WidgetPush;

/// <summary>The person and the grant a caller acts under. A caller reaches only the tokens of both.</summary>
public readonly record struct WidgetPushOwner(Guid SubjectId, Guid GrantId);

/// <summary>What a registration came to.</summary>
public enum WidgetPushTokenOutcome
{
    Registered,

    /// <summary>The caller has no registration of the id it named.</summary>
    NotFound,

    /// <summary>The app id is not in <see cref="WidgetPushOptions.AllowedAppIds"/>.</summary>
    AppNotAllowed,

    /// <summary>The grant holds <see cref="WidgetPushTokens.MaxTokensPerGrant"/> tokens already.</summary>
    LimitReached,

    /// <summary>The grant ended after the request was let in.</summary>
    GrantEnded,
}

/// <summary>The push tokens with which apps let a server refresh their widgets.</summary>
/// <remarks>
/// A token belongs to the last grant that registered it. One that comes again under another grant is deleted and
/// inserted anew, so no id, time or install of the earlier owner passes to the new one.
/// </remarks>
public sealed class WidgetPushTokens(
    INocturneDbContextFactory contexts, IOptionsMonitor<WidgetPushOptions> options, TimeProvider time)
{
    /// <summary>
    /// A person has one grant for an app on all their phones, and each phone can hold more than one token.
    /// </summary>
    public const int MaxTokensPerGrant = 20;

    private const int TokenLockClass = 0x4E47_5754;

    /// <summary>Whether this server sends widget pushes. Nothing sends them yet.</summary>
    public static bool CanSend => false;

    /// <summary>The caller's registrations, the last registered first.</summary>
    public async Task<IReadOnlyList<WidgetPushTokenDto>> GetAsync(WidgetPushOwner owner, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.WidgetPushTokens.AsNoTracking()
            .Where(t => t.SubjectId == owner.SubjectId && t.GrantId == owner.GrantId)
            .OrderByDescending(t => t.LastRegisteredAt).ThenBy(t => t.Id)
            .Select(t => new WidgetPushTokenDto
            {
                Id = t.Id,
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
    /// caller's registration <paramref name="replaces"/>.
    /// </summary>
    public async Task<(WidgetPushTokenOutcome Outcome, WidgetPushTokenDto? Token)> RegisterAsync(
        WidgetPushOwner owner, WidgetPushTokenRequest request, Guid? replaces, CancellationToken ct)
    {
        if (!options.CurrentValue.AllowedAppIds.Contains(request.AppId, StringComparer.Ordinal))
            return (WidgetPushTokenOutcome.AppNotAllowed, null);

        var hash = CredentialHash.PushToken(request.Token);
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync<(WidgetPushTokenOutcome, WidgetPushTokenDto?)>(async token =>
        {
            // The grant's row orders the registrations of one grant, so the count holds, and orders them against its revocation.
            if (!await HoldGrantAsync(db, owner, token))
                return (WidgetPushTokenOutcome.GrantEnded, null);

            // Two grants can register a token that has no row to lock yet.
            await db.LockForTransactionAsync(TokenLockClass, $"{db.TenantId}|{hash}", token);
            var rows = await db.WidgetPushTokens
                .FromSql($"SELECT * FROM widget_push_tokens WHERE token_hash = {hash} OR id = {replaces ?? Guid.Empty} ORDER BY id FOR UPDATE")
                .ToListAsync(token);
            var held = rows.Find(t => t.TokenHash == hash);
            var row = rows.Find(t => IsOf(t, owner) && (replaces is { } id ? t.Id == id : t.TokenHash == hash));
            if (row is null && replaces is not null)
                return (WidgetPushTokenOutcome.NotFound, null);

            if (row is null && await db.WidgetPushTokens.CountAsync(t => t.GrantId == owner.GrantId, token) >= MaxTokensPerGrant)
                return (WidgetPushTokenOutcome.LimitReached, null);

            if (held is not null && held != row)
                db.WidgetPushTokens.Remove(held);

            var now = time.GetUtcNow().UtcDateTime;
            if (row is null)
            {
                row = new WidgetPushTokenEntity
                {
                    Id = Guid.CreateVersion7(),
                    SubjectId = owner.SubjectId,
                    GrantId = owner.GrantId,
                    CreatedAt = now,
                };
                db.WidgetPushTokens.Add(row);
            }

            row.InstallId = request.InstallId;
            row.Token = request.Token.ToLowerInvariant();
            row.TokenHash = hash;
            row.Environment = request.Environment;
            row.AppId = request.AppId;
            row.LastRegisteredAt = now;
            await db.SaveChangesAsync(token);
            return (WidgetPushTokenOutcome.Registered, ToDto(row));
        }, ct: ct);
    }

    /// <summary>Deletes the caller's registration <paramref name="id"/>. False when it has none of that id.</summary>
    public async Task<bool> RemoveAsync(WidgetPushOwner owner, Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            var row = await db.WidgetPushTokens
                .FromSql($"""
                    SELECT * FROM widget_push_tokens
                    WHERE id = {id} AND subject_id = {owner.SubjectId} AND grant_id = {owner.GrantId} FOR UPDATE
                    """)
                .SingleOrDefaultAsync(token);
            if (row is null)
                return false;

            db.WidgetPushTokens.Remove(row);
            await db.SaveChangesAsync(token);
            return true;
        }, ct: ct);
    }

    private static bool IsOf(WidgetPushTokenEntity row, WidgetPushOwner owner) =>
        row.SubjectId == owner.SubjectId && row.GrantId == owner.GrantId;

    private async Task<bool> HoldGrantAsync(NocturneDbContext db, WidgetPushOwner owner, CancellationToken ct)
    {
        var grant = await db.OAuthGrants
            .FromSql($"SELECT * FROM oauth_grants WHERE id = {owner.GrantId} FOR NO KEY UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        return grant is { GrantType: OAuthGrantTypes.App, RevokedAt: null }
            && grant.SubjectId == owner.SubjectId
            && !(grant.ExpiresAt <= time.GetUtcNow().UtcDateTime);
    }

    private static WidgetPushTokenDto ToDto(WidgetPushTokenEntity row) => new()
    {
        Id = row.Id,
        InstallId = row.InstallId,
        AppId = row.AppId,
        Environment = row.Environment,
        CreatedAt = row.CreatedAt,
        LastRegisteredAt = row.LastRegisteredAt,
    };
}
