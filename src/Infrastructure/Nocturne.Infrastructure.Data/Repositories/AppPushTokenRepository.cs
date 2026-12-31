using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LiveActivities;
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
        // An app replaces the token of its activity without the id of the old one, which it may not have any more.
        var onePerInstall = AppPushTokenKinds.IsLiveActivity(write.Kind);
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync<(AppPushTokenOutcome, AppPushTokenRecord?)>(async token =>
        {
            await db.LockSubjectRowSharedAsync(owner.SubjectId, token);
            // The grant's row orders the registrations of one grant, so the count holds, and orders them against its revocation.
            if (!await HoldGrantAsync(db, owner, token) || await SignedOutSinceAsync(db, owner.GrantId, signIn, token))
                return (AppPushTokenOutcome.GrantEnded, null);

            // Two grants can register a token that has no row to lock yet.
            await db.LockForTransactionAsync(TokenLockClass, $"{db.TenantId}|{write.Kind}|{hash}", token);
            var locked = await db.AppPushTokens
                .FromSql($"""
                    SELECT * FROM app_push_tokens
                    WHERE (kind = {write.Kind} AND (token_hash = {hash} OR id = {replaces ?? Guid.Empty}))
                        OR ({onePerInstall} AND grant_id = {owner.GrantId} AND install_id = {write.InstallId}
                            AND kind = ANY({AppPushTokenKinds.LiveActivity.ToArray()}))
                    ORDER BY id FOR UPDATE
                    """)
                .ToListAsync(token);
            var rows = locked.FindAll(t => t.Kind == write.Kind);
            var held = rows.Find(t => t.TokenHash == hash);
            var own = rows.FindAll(t => t.SubjectId == owner.SubjectId && t.GrantId == owner.GrantId);
            var row = replaces is { } id
                ? own.Find(t => t.Id == id)
                : own.Find(t => t.TokenHash == hash) ?? (onePerInstall ? own.FirstOrDefault() : null);
            if (row is null && replaces is not null)
                return (AppPushTokenOutcome.NotFound, null);

            if (row is null
                && await db.AppPushTokens.CountAsync(t => t.GrantId == owner.GrantId && t.Kind == write.Kind, token) >= maxPerKind)
                return (AppPushTokenOutcome.LimitReached, null);

            db.AppPushTokens.RemoveRange(rows.Where(t => t != row && (t == held || (onePerInstall && own.Contains(t)))));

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

            var isNew = row.TokenHash != hash;
            if (write.Kind == AppPushTokenKinds.LiveActivityUpdate)
            {
                // Another token is another activity, or one that has to show the reading again: nothing was sent to it.
                if (isNew)
                    (row.LastPushedReadingAt, row.LastPushAt, row.LastPushAnswer) = (null, null, LiveActivityAnswer.None);
                row.ActivityStartedAt = TimeBounds.Earlier(now, write.ActivityStartedAt);
            }
            // The gap is the token's, so it moves with the token from the row that held it. The time of a reading that
            // another person was shown does not. The tries to start an activity are the install's, so they stay.
            else if (isNew && write.Kind != AppPushTokenKinds.LiveActivityStart)
            {
                (row.LastPushedReadingAt, row.LastPushAt) = (null, held?.LastPushAt);
            }

            if (onePerInstall)
            {
                // An app that was opened starts an activity itself, so the server leaves it the time.
                var startsItself = write.Kind == AppPushTokenKinds.LiveActivityStart
                    && !locked.Any(t => t.ActivityStartedAt > now - LiveActivityTiming.LongestRun);
                foreach (var start in locked.Where(t => t.Kind == AppPushTokenKinds.LiveActivityStart))
                {
                    if (startsItself || start.DismissedAt is not null || start.UnansweredStarts > 0)
                        (start.DismissedAt, start.UnansweredStarts, start.TurnedOnAt) = (null, 0, now);
                }
            }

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
    public async Task RemoveLiveActivityAsync(AppPushOwner owner, string installId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        await db.ExecuteInTransactionAsync(
            async token =>
            {
                // A registration holds the grant too, so one that came first is removed here.
                await db.HoldGrantsAsync([owner.GrantId], token);
                db.AppPushTokens.RemoveRange(await db.AppPushTokens
                    .FromSql($"""
                        SELECT * FROM app_push_tokens
                        WHERE subject_id = {owner.SubjectId} AND grant_id = {owner.GrantId} AND install_id = {installId}
                            AND kind = ANY({AppPushTokenKinds.LiveActivity.ToArray()}) ORDER BY id FOR UPDATE
                        """)
                    .ToListAsync(token));
                return await db.SaveChangesAsync(token);
            },
            ct: ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppPushTarget>> GetOfSignedInAppsAsync(
        IReadOnlyCollection<string> kinds, DateTime registeredAfter, DateTime now, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var signedIn = SignedInApps(db, now);
        return await db.AppPushTokens.AsNoTracking()
            .Where(t => kinds.Contains(t.Kind) && t.LastRegisteredAt > registeredAfter && db.Tenants.Any(s => s.Id == t.TenantId && s.IsActive))
            .Join(signedIn, t => new { Id = t.GrantId, t.SubjectId }, g => new { g.Id, g.SubjectId }, (t, g) => new { t, g.Scopes })
            .OrderBy(row => row.t.Id)
            .Select(row => new AppPushTarget
            {
                Id = row.t.Id,
                Owner = new AppPushOwner(row.t.SubjectId, row.t.GrantId),
                Kind = row.t.Kind,
                InstallId = row.t.InstallId,
                Token = row.t.Token,
                Environment = row.t.Environment,
                AppId = row.t.AppId,
                LastPushedReadingAt = row.t.LastPushedReadingAt,
                LastPushAt = row.t.LastPushAt,
                LastPushAnswer = row.t.LastPushAnswer,
                CreatedAt = row.t.CreatedAt,
                ActivityStartedAt = row.t.ActivityStartedAt,
                UnansweredStarts = row.t.UnansweredStarts,
                DismissedAt = row.t.DismissedAt,
                TurnedOnAt = row.t.TurnedOnAt,
                GrantScopes = row.Scopes,
            })
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<bool> ClaimPushAsync(
        AppPushTarget target, DateTime readingAt, DateTime now, CancellationToken ct = default)
    {
        var hash = CredentialHash.PushToken(target.Token);
        var unanswered = target.Kind == AppPushTokenKinds.LiveActivityStart ? target.UnansweredStarts + 1 : 0;
        await using var db = await contexts.CreateAsync(ct);
        return await db.AppPushTokens
            .Where(t => t.Id == target.Id && t.TokenHash == hash && t.Environment == target.Environment && t.AppId == target.AppId
                && t.LastPushAt == target.LastPushAt && t.LastPushedReadingAt == target.LastPushedReadingAt
                && t.UnansweredStarts == target.UnansweredStarts && t.DismissedAt == target.DismissedAt && t.TurnedOnAt == target.TurnedOnAt)
            .ExecuteUpdateAsync(
                set => set.SetProperty(t => t.LastPushAt, now)
                    .SetProperty(t => t.LastPushedReadingAt, readingAt)
                    .SetProperty(t => t.LastPushAnswer, LiveActivityAnswer.None)
                    .SetProperty(t => t.UnansweredStarts, unanswered), ct) == 1;
    }

    /// <inheritdoc />
    public async Task RecordAnswerAsync(
        AppPushTarget target, DateTime claimedAt, LiveActivityAnswer answer, CancellationToken ct = default)
    {
        var hash = CredentialHash.PushToken(target.Token);
        await using var db = await contexts.CreateAsync(ct);
        var claimed = db.AppPushTokens.Where(t => t.Id == target.Id && t.TokenHash == hash && t.LastPushAt == claimedAt);
        if (answer == LiveActivityAnswer.Taken)
            await claimed.ExecuteUpdateAsync(set => set.SetProperty(t => t.LastPushAnswer, answer), ct);
        else
            await claimed.ExecuteUpdateAsync(
                set => set.SetProperty(t => t.LastPushAnswer, answer).SetProperty(t => t.UnansweredStarts, Uncounted(target)), ct);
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
                    .SetProperty(t => t.LastPushedReadingAt, target.LastPushedReadingAt)
                    .SetProperty(t => t.LastPushAnswer, target.LastPushAnswer)
                    .SetProperty(t => t.UnansweredStarts, Uncounted(target)), ct);
    }

    /// <summary>The starts without the one that the claim of <paramref name="target"/> counted, unless a registration set them back since.</summary>
    private static Expression<Func<AppPushTokenEntity, int>> Uncounted(AppPushTarget target) =>
        t => t.UnansweredStarts == target.UnansweredStarts + 1 ? target.UnansweredStarts : t.UnansweredStarts;

    /// <inheritdoc />
    public async Task<bool> RemoveDeadAsync(
        AppPushTarget target, DateTime deadSince, AppPushTarget? dismissed = null, CancellationToken ct = default)
    {
        var hash = CredentialHash.PushToken(target.Token);
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                // The lock waits for a registration of the same token, and the row is then read as that left it.
                var rows = await db.AppPushTokens
                    .FromSql($"""
                        SELECT * FROM app_push_tokens
                        WHERE (id = {target.Id} AND token_hash = {hash} AND environment = {target.Environment}
                                AND (last_registered_at <= {deadSince} OR kind = {AppPushTokenKinds.LiveActivityUpdate}))
                            OR id = {dismissed?.Id ?? Guid.Empty}
                        ORDER BY id FOR UPDATE
                        """)
                    .ToListAsync(token);
                var dead = rows.FindAll(t => t.Id == target.Id);
                if (dead.Count > 0 && rows.Find(t => t.Id == dismissed?.Id) is { } start
                    && start.LastPushAt == dismissed?.LastPushAt && start.UnansweredStarts == dismissed?.UnansweredStarts)
                {
                    // A person who opened the app since then is about to get an activity from it.
                    if (start.LastRegisteredAt > deadSince)
                        start.TurnedOnAt = start.LastRegisteredAt;
                    else
                        start.DismissedAt = deadSince;
                }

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
