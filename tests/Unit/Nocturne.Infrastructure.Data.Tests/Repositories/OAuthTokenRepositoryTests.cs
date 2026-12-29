using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="OAuthTokenRepository"/> over SQLite, which runs the conditional updates the claims are
/// made of: each claim is granted once, the pinned sweep reaches only its tenant, and a lookup
/// carries what the token's grant says. The revoke of a grant's tokens runs on a unit of work and
/// is covered with the grant repository.
/// </summary>
public class OAuthTokenRepositoryTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _otherTenant = Guid.CreateVersion7();
    private readonly Guid _subject = Guid.CreateVersion7();
    private readonly Guid _client = Guid.CreateVersion7();
    private readonly Guid _grant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public OAuthTokenRepositoryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant).SeedTenant(_otherTenant, "other");
        using var db = _db.CreateContext();
        db.Subjects.Add(new SubjectEntity { Id = _subject, Name = "Owner" });
        db.OAuthClients.Add(new OAuthClientEntity { Id = _client, ClientId = "app", RedirectUris = "[]" });
        db.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = _grant,
            ClientEntityId = _client,
            SubjectId = _subject,
            Scopes = ["glucose.read"],
            GrantType = "app",
            LimitTo24Hours = true,
        });
        db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private OAuthTokenRepository Repository(Guid? tenant = null) =>
        new(new TestNocturneDbContextFactory(_db.CreateContext(tenant ?? _tenant)));

    private NewAuthorizationCode Code(string hash, DateTime? expiresAt = null) => new(
        _client, _subject, hash, ["glucose.read"], "https://app.example/cb", "challenge",
        expiresAt ?? Now.AddMinutes(10), LimitTo24Hours: false);

    private NewOAuthRefreshToken Token(string hash, Guid? tenant = null, Guid? grant = null) =>
        new(tenant ?? _tenant, grant ?? _grant, hash, Now.AddDays(90));

    [Fact]
    public async Task AnAuthorizationCodeIsClaimedOnce()
    {
        var repo = Repository();
        await repo.StoreAuthorizationCodeAsync(Code("code"), Now, CancellationToken.None);

        (await repo.TryClaimAuthorizationCodeAsync("code", Now, CancellationToken.None)).Should().BeTrue();
        (await repo.TryClaimAuthorizationCodeAsync("code", Now, CancellationToken.None)).Should().BeFalse();

        var stored = await repo.FindAuthorizationCodeAsync("code", CancellationToken.None);
        stored!.RedeemedAt.Should().Be(Now);
        stored.ClientId.Should().Be("app");
    }

    [Fact]
    public async Task ANewerAuthorizationCodeEndsTheUnusedOnesBeforeIt()
    {
        var repo = Repository();
        await repo.StoreAuthorizationCodeAsync(Code("first"), Now, CancellationToken.None);

        await repo.StoreAuthorizationCodeAsync(Code("second"), Now, CancellationToken.None);

        (await repo.TryClaimAuthorizationCodeAsync("first", Now, CancellationToken.None)).Should().BeFalse();
        (await repo.TryClaimAuthorizationCodeAsync("second", Now, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task AnExpiredOrUnknownAuthorizationCodeCannotBeClaimed()
    {
        var repo = Repository();
        await repo.StoreAuthorizationCodeAsync(Code("stale", expiresAt: Now.AddMinutes(-1)), Now, CancellationToken.None);

        (await repo.TryClaimAuthorizationCodeAsync("stale", Now, CancellationToken.None)).Should().BeFalse();
        (await repo.TryClaimAuthorizationCodeAsync("missing", Now, CancellationToken.None)).Should().BeFalse();
        (await repo.FindAuthorizationCodeAsync("stale", CancellationToken.None))!.RedeemedAt.Should().BeNull();
    }

    [Fact]
    public async Task AnEndedAuthorizationCodeIsKeptAndCannotBeClaimed()
    {
        var repo = Repository();
        await repo.StoreAuthorizationCodeAsync(Code("code"), Now, CancellationToken.None);

        await repo.ExpireAuthorizationCodeAsync("code", Now, CancellationToken.None);

        (await repo.TryClaimAuthorizationCodeAsync("code", Now, CancellationToken.None)).Should().BeFalse();
        var stored = await repo.FindAuthorizationCodeAsync("code", CancellationToken.None);
        stored!.ExpiresAt.Should().Be(Now);
        stored.RedeemedAt.Should().BeNull();
    }

    private static readonly RefreshReuseGrace Grace = new(TimeSpan.FromSeconds(10), Redemptions: 1);

    private Task<RefreshTokenStanding> RotateAsync(Guid token, string successor, DateTime now) =>
        Repository().RedeemRefreshTokenAsync(token, Token(successor), Grace, now, CancellationToken.None);

    private async Task<OAuthRefreshTokenEntity> StoredAsync(string hash)
    {
        await using var db = _db.CreateContext();
        return await db.OAuthRefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == hash);
    }

    [Fact]
    public async Task ARotationLinksTheTokenAndItsReplacementBothWays()
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);

        (await RotateAsync(token, "t2", Now)).Should().Be(RefreshTokenStanding.Live);

        var rotated = await StoredAsync("t1");
        var replacement = await StoredAsync("t2");
        rotated.RevokedAt.Should().Be(Now);
        rotated.ReplacedById.Should().Be(replacement.Id);
        rotated.RotatedFromId.Should().BeNull();
        replacement.RevokedAt.Should().BeNull();
        replacement.RotatedFromId.Should().Be(token);
        replacement.GrantId.Should().Be(_grant);
    }

    [Fact]
    public async Task ARotationAfterALostAnswerRetiresTheReplacementsAndStartsTheGraceOver()
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        await RotateAsync(token, "t2", Now);
        (await RotateAsync(token, "t3", Now.AddSeconds(10))).Should().Be(RefreshTokenStanding.Concurrent);
        var later = Now.AddMinutes(5);

        (await RotateAsync(token, "t4", later)).Should().Be(RefreshTokenStanding.AnswerLost);

        var latest = await StoredAsync("t4");
        foreach (var hash in new[] { "t2", "t3" })
        {
            var retired = await StoredAsync(hash);
            retired.RevokedAt.Should().Be(later);
            retired.ReplacedById.Should().Be(latest.Id);
        }
        var rotated = await StoredAsync("t1");
        rotated.RevokedAt.Should().Be(later);
        rotated.ReplacedById.Should().Be(latest.Id);
        rotated.GraceRedemptions.Should().Be(0);
        (await RotateAsync(token, "t5", later.AddSeconds(1))).Should().Be(RefreshTokenStanding.Concurrent);
        (await RotateAsync(token, "t6", later.AddHours(1))).Should().Be(RefreshTokenStanding.AnswerLost);
    }

    [Fact]
    public async Task AReplacementOnRecordForNoOneMakesTheOldTokenReuse()
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        await RotateAsync(token, "t2", Now);
        await using (var db = _db.CreateContext())
        {
            // What a version before rotated_from_id does for a parallel refresh.
            await db.OAuthRefreshTokens.Where(t => t.Id == token)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.GraceRedemptions, 1));
        }

        (await RotateAsync(token, "t3", Now.AddMinutes(5))).Should().Be(RefreshTokenStanding.Reused);
    }

    [Fact]
    public async Task AReplacementRotatedByAnOlderVersionCountsAsUsed()
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        await RotateAsync(token, "t2", Now);
        var unrecorded = await Repository().StoreRefreshTokenAsync(Token("old-version"), CancellationToken.None);
        await using (var db = _db.CreateContext())
        {
            await db.OAuthRefreshTokens.Where(t => t.TokenHash == "t2").ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RevokedAt, Now)
                .SetProperty(t => t.ReplacedById, unrecorded));
        }

        (await RotateAsync(token, "t3", Now.AddMinutes(5))).Should().Be(RefreshTokenStanding.Reused);
    }

    [Fact]
    public async Task ARefusedRotationStoresNothing()
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        (await Repository().RevokeRefreshTokenAsync(token, Now, CancellationToken.None)).Should().BeTrue();

        (await RotateAsync(token, "t2", Now)).Should().Be(RefreshTokenStanding.SignedOut);
        (await RotateAsync(Guid.CreateVersion7(), "t3", Now)).Should().Be(RefreshTokenStanding.SignedOut);

        await using var db = _db.CreateContext();
        (await db.OAuthRefreshTokens.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    public async Task ReplacementsAllSignedOutAreNotUndone(int secondsLater)
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        await RotateAsync(token, "t2", Now);
        await RotateAsync(token, "t3", Now);
        foreach (var hash in new[] { "t2", "t3" })
            await Repository().RevokeRefreshTokenAsync((await StoredAsync(hash)).Id, Now, CancellationToken.None);

        (await RotateAsync(token, "t4", Now.AddSeconds(secondsLater))).Should().Be(RefreshTokenStanding.SignedOut);
    }

    [Theory]
    [InlineData("t2", "t3", false)]
    [InlineData("t2", "t3", true)]
    [InlineData("t3", "t2", false)]
    [InlineData("t3", "t2", true)]
    public async Task ASignOutOfOneReplacementDoesNotHideTheOther(string signedOut, string other, bool otherIsUsed)
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        await RotateAsync(token, "t2", Now);
        await RotateAsync(token, "t3", Now);
        await Repository().RevokeRefreshTokenAsync((await StoredAsync(signedOut)).Id, Now, CancellationToken.None);
        if (otherIsUsed)
            await RotateAsync((await StoredAsync(other)).Id, "t4", Now);

        (await RotateAsync(token, "t5", Now)).Should().Be(RefreshTokenStanding.Reused);
        (await RotateAsync(token, "t5", Now.AddMinutes(5))).Should().Be(RefreshTokenStanding.Reused);
    }

    [Theory]
    [InlineData(0, RefreshTokenStanding.SignedOut)]
    [InlineData(300, RefreshTokenStanding.Reused)]
    public async Task ASignedOutReplacementAnOlderVersionStoredIsRefusedInTheWindowAndReuseAfterIt(
        int secondsLater, RefreshTokenStanding expected)
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        var unrecorded = await Repository().StoreRefreshTokenAsync(Token("t2"), CancellationToken.None);
        await using (var db = _db.CreateContext())
        {
            await db.OAuthRefreshTokens.Where(t => t.Id == token).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RevokedAt, Now)
                .SetProperty(t => t.ReplacedById, unrecorded));
        }
        await Repository().RevokeRefreshTokenAsync(unrecorded, Now, CancellationToken.None);

        (await RotateAsync(token, "t3", Now.AddSeconds(secondsLater))).Should().Be(expected);
    }

    [Fact]
    public async Task ARetiredReplacementStaysRetiredWhenWhatReplacedItIsSignedOut()
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        await RotateAsync(token, "t2", Now);
        await RotateAsync(token, "t3", Now.AddMinutes(5));
        await Repository().RevokeRefreshTokenAsync((await StoredAsync("t3")).Id, Now, CancellationToken.None);

        (await RotateAsync((await StoredAsync("t2")).Id, "t4", Now.AddMinutes(5))).Should().Be(RefreshTokenStanding.Retired);
    }

    [Fact]
    public async Task ARotationWhoseCommitReportsFailureButLandedIsNotJudgedAgain()
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var retrying = new OAuthTokenRepository(TestDbContextFactory.ForOptions(
            TransactionFaultOptions.RetryingSqlite(_db.Connection, fault), _tenant));

        (await retrying.RedeemRefreshTokenAsync(token, Token("t2"), Grace, Now, CancellationToken.None))
            .Should().Be(RefreshTokenStanding.Live);

        fault.Fired.Should().BeTrue();
        (await StoredAsync("t1")).GraceRedemptions.Should().Be(0);
        await using var db = _db.CreateContext();
        (await db.OAuthRefreshTokens.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task ASignOutIsNotStampedAgain()
    {
        var token = await Repository().StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);

        (await Repository().RevokeRefreshTokenAsync(token, Now, CancellationToken.None)).Should().BeTrue();
        (await Repository().RevokeRefreshTokenAsync(token, Now.AddHours(1), CancellationToken.None)).Should().BeFalse();

        (await StoredAsync("t1")).RevokedAt.Should().Be(Now);
    }

    [Fact]
    public async Task ARefreshTokenCarriesWhatItsGrantSays()
    {
        var repo = Repository();
        await repo.StoreRefreshTokenAsync(Token("t1"), CancellationToken.None);

        var found = await repo.FindRefreshTokenAsync("t1", CancellationToken.None);

        found!.Grant.Should().Be(new OAuthRefreshTokenGrant(
            _grant, _tenant, _subject, found.Grant!.Scopes, "app", LimitTo24Hours: true, IsRevoked: false, ExpiresAt: null));
        found.Grant.Scopes.Should().Equal("glucose.read");
        (await repo.FindRefreshTokenAsync("missing", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ADeviceCodeIsRedeemedOnce()
    {
        var repo = Repository();
        var id = await repo.StoreDeviceCodeAsync(
            new NewDeviceCode("app", "device", "BCDFGHJK", ["glucose.read"], Now.AddMinutes(30), 5), CancellationToken.None);
        (await repo.ApproveDeviceCodeAsync(id, _subject, _grant, Now, CancellationToken.None)).Should().BeTrue();

        (await repo.TryRedeemDeviceCodeAsync(id, Now, CancellationToken.None)).Should().BeTrue();
        (await repo.TryRedeemDeviceCodeAsync(id, Now.AddSeconds(1), CancellationToken.None)).Should().BeFalse();

        var stored = await repo.FindDeviceCodeAsync("device", CancellationToken.None);
        stored!.RedeemedAt.Should().Be(Now);
        stored.GrantId.Should().Be(_grant);
        stored.SubjectId.Should().Be(_subject);
        (await repo.UserCodeExistsAsync("BCDFGHJK", CancellationToken.None)).Should().BeTrue();
        (await repo.FindDeviceCodeByUserCodeAsync("BCDFGHJK", CancellationToken.None))!.Id.Should().Be(id);
    }

    [Fact]
    public async Task APendingDeviceCodeTakesOneDecisionAndKeepsIt()
    {
        var repo = Repository();
        var approved = await repo.StoreDeviceCodeAsync(
            new NewDeviceCode("app", "approved", "BCDFGHJK", ["glucose.read"], Now.AddMinutes(30), 5), CancellationToken.None);
        var denied = await repo.StoreDeviceCodeAsync(
            new NewDeviceCode("app", "denied", "MNPQRSTV", ["glucose.read"], Now.AddMinutes(30), 5), CancellationToken.None);

        (await repo.ApproveDeviceCodeAsync(approved, _subject, _grant, Now, CancellationToken.None)).Should().BeTrue();
        (await repo.DenyDeviceCodeAsync(approved, Now.AddSeconds(1), CancellationToken.None)).Should().BeFalse();
        (await repo.ApproveDeviceCodeAsync(approved, Guid.CreateVersion7(), Guid.CreateVersion7(), Now.AddSeconds(2), CancellationToken.None))
            .Should().BeFalse();
        (await repo.DenyDeviceCodeAsync(denied, Now, CancellationToken.None)).Should().BeTrue();
        (await repo.ApproveDeviceCodeAsync(denied, _subject, _grant, Now.AddSeconds(1), CancellationToken.None)).Should().BeFalse();
        (await repo.DenyDeviceCodeAsync(denied, Now.AddSeconds(2), CancellationToken.None)).Should().BeFalse();

        var approvedCode = await repo.FindDeviceCodeAsync("approved", CancellationToken.None);
        approvedCode!.ApprovedAt.Should().Be(Now);
        approvedCode.DeniedAt.Should().BeNull();
        approvedCode.GrantId.Should().Be(_grant);
        approvedCode.SubjectId.Should().Be(_subject);
        var deniedCode = await repo.FindDeviceCodeAsync("denied", CancellationToken.None);
        deniedCode!.DeniedAt.Should().Be(Now);
        deniedCode.ApprovedAt.Should().BeNull();
        deniedCode.GrantId.Should().BeNull();
    }

    [Fact]
    public async Task APollIsRecordedAndEachBumpAddsToTheInterval()
    {
        var repo = Repository();
        var id = await repo.StoreDeviceCodeAsync(
            new NewDeviceCode("app", "device", "BCDFGHJK", ["glucose.read"], Now.AddMinutes(30), 5), CancellationToken.None);

        (await repo.RecordDevicePollAsync(id, Now, CancellationToken.None)).Should().BeTrue();
        (await repo.RecordDevicePollAsync(Guid.CreateVersion7(), Now, CancellationToken.None)).Should().BeFalse();
        (await repo.BumpDeviceCodeIntervalAsync(id, 5, CancellationToken.None)).Should().BeTrue();
        (await repo.BumpDeviceCodeIntervalAsync(id, 5, CancellationToken.None)).Should().BeTrue();
        (await repo.BumpDeviceCodeIntervalAsync(Guid.CreateVersion7(), 5, CancellationToken.None)).Should().BeFalse();

        var stored = await repo.FindDeviceCodeAsync("device", CancellationToken.None);
        stored!.LastPolledAt.Should().Be(Now);
        stored.Interval.Should().Be(15);
        (await repo.ApproveDeviceCodeAsync(Guid.CreateVersion7(), _subject, _grant, Now, CancellationToken.None)).Should().BeFalse();
        (await repo.DenyDeviceCodeAsync(Guid.CreateVersion7(), Now, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ASweepDeletesARefreshTokenOnlyOnceItHasExpired_WhateverBecameOfIt()
    {
        var cutoff = Now.AddHours(-1);
        var before = cutoff.AddMinutes(-1);
        var grace = new RefreshReuseGrace(TimeSpan.FromSeconds(10), 1);
        var repo = Repository();
        await repo.StoreRefreshTokenAsync(Token("expired") with { ExpiresAt = before }, CancellationToken.None);
        var expiredRotated = await repo.StoreRefreshTokenAsync(Token("expired-rotated") with { ExpiresAt = before }, CancellationToken.None);
        await repo.RedeemRefreshTokenAsync(
            expiredRotated, Token("its-replacement") with { ExpiresAt = cutoff }, grace, before, CancellationToken.None);
        var reused = await repo.StoreRefreshTokenAsync(Token("reused"), CancellationToken.None);
        await repo.RedeemRefreshTokenAsync(reused, Token("used"), grace, before.AddDays(-60), CancellationToken.None);
        var used = await repo.FindRefreshTokenAsync("used", CancellationToken.None);
        await repo.RedeemRefreshTokenAsync(used!.Id, Token("current"), grace, before.AddDays(-50), CancellationToken.None);
        var otherGrant = Guid.CreateVersion7();
        await using (var other = _db.CreateContext(_otherTenant))
        {
            other.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = otherGrant,
                SubjectId = _subject,
                Scopes = ["glucose.read"],
                GrantType = "direct",
            });
            await other.SaveChangesAsync();
        }

        await Repository(_otherTenant).StoreRefreshTokenAsync(
            Token("other-site", _otherTenant, otherGrant) with { ExpiresAt = before }, CancellationToken.None);

        var deleted = await Repository(_otherTenant).DeleteExpiredRefreshTokensAsync(_tenant, cutoff, batchSize: 10, CancellationToken.None);

        deleted.Should().Be(2);
        await using var check = _db.CreateContext(Guid.Empty);
        (await check.OAuthRefreshTokens.IgnoreQueryFilters().Select(t => t.TokenHash).ToListAsync())
            .Should().BeEquivalentTo("its-replacement", "reused", "used", "current", "other-site");
        (await repo.JudgeRefreshTokenAsync(reused, grace, Now, CancellationToken.None)).Should().Be(RefreshTokenStanding.Reused);
    }

    [Fact]
    public async Task DeletingExpiredCodesIsPinnedToTheTenantGiven()
    {
        var cutoff = Now.AddHours(-1);
        await Repository().StoreAuthorizationCodeAsync(Code("old", expiresAt: cutoff.AddMinutes(-1)), Now, CancellationToken.None);
        await Repository().StoreAuthorizationCodeAsync(Code("live"), Now, CancellationToken.None);
        await Repository().StoreDeviceCodeAsync(
            new NewDeviceCode("app", "old-device", "BCDFGHJK", ["glucose.read"], cutoff.AddMinutes(-1), 5), CancellationToken.None);
        await Repository(_otherTenant).StoreDeviceCodeAsync(
            new NewDeviceCode("app", "other-device", "MNPQRSTV", ["glucose.read"], cutoff.AddMinutes(-1), 5), CancellationToken.None);

        var deleted = await Repository(_otherTenant).DeleteExpiredCodesAsync(_tenant, cutoff, CancellationToken.None);

        deleted.Should().Be(new ExpiredCodeDeletion(DeviceCodes: 1, AuthorizationCodes: 1));
        await using var check = _db.CreateContext(Guid.Empty);
        (await check.OAuthAuthorizationCodes.IgnoreQueryFilters().Select(c => c.CodeHash).ToListAsync()).Should().Equal("live");
        (await check.OAuthDeviceCodes.IgnoreQueryFilters().Select(d => d.DeviceCodeHash).ToListAsync()).Should().Equal("other-device");
    }
}
