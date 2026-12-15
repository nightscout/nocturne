using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="AlertInviteRepository"/> on PostgreSQL under the runtime role: an invite lasts its lifetime,
/// no longer than its maker's access, is made and redeemed only while its maker is a member in force, is
/// judged valid exactly when a redeem would claim it, and a redeem or revoke that loses a race with a
/// deletion of the invite answers as for a missing invite.
/// </summary>
[Trait("Category", "Integration")]
public class AlertInviteRepositoryPostgresTests(AlertInviteRepositoryPostgresTests.Database database)
    : IClassFixture<AlertInviteRepositoryPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("alert_invite_repository");

    private sealed record Seeded(Guid Tenant, Guid Channel, Guid Maker);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private async Task<Seeded> SeedAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "alert-invite-repository");
        }

        var rule = Guid.CreateVersion7();
        var channel = Guid.CreateVersion7();
        await using var db = Context(tenant);
        db.AlertRules.Add(new AlertRuleEntity { Id = rule, TenantId = tenant, Name = "Urgent low" });
        db.AlertRuleChannels.Add(new AlertRuleChannelEntity
        {
            Id = channel,
            TenantId = tenant,
            AlertRuleId = rule,
            ChannelType = ChannelType.Webhook,
            Destination = "https://example.invalid/hook",
        });
        await db.SaveChangesAsync(Ct);
        return new Seeded(tenant, channel, await MemberAsync(tenant, $"{slug}-maker"));
    }

    private async Task<Guid> MemberAsync(Guid tenant, string name)
    {
        var contexts = new SuppliedContextFactory(() => Context(tenant));
        var subject = await new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(new NewSubject(name), Ct);
        (await new TenantMembershipRepository(contexts, AccountLinkRoutes.Off)
                .AddMemberAsync(new NewTenantMember(tenant, subject, []) { How = MembershipJoinHow.Direct, By = null }, Ct))
            .Should().BeTrue();
        return subject;
    }

    private AlertInviteRepository Repository(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    /// <summary>
    /// A repository whose contexts delete invite <paramref name="id"/> on another connection just before
    /// their first write to it, as a removal that commits between the read and the write does.
    /// </summary>
    private AlertInviteRepository RacingRepository(Guid tenant, Guid id)
    {
        var hook = new BeforeStatement(BeforeStatement.WriteOf("alert_invites"), 1, async () =>
        {
            await using var other = Context(tenant);
            await other.AlertInvites.Where(i => i.Id == id).ExecuteDeleteAsync(Ct);
        });
        return new(new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, [hook])));
    }

    private async Task<bool> ExistsAsync(Seeded s, Guid id)
    {
        await using var db = Context(s.Tenant);
        return await db.AlertInvites.AsNoTracking().AnyAsync(i => i.Id == id, Ct);
    }

    private async Task<AlertInviteRecord> CreateAsync(Seeded s) =>
        (await Repository(s.Tenant).CreateAsync(new NewAlertInvite(s.Maker, s.Channel, "view_acknowledge", Now), Ct))!;

    private Task<AlertInviteValidity> ValidateAsync(Seeded s, string token, DateTime at) =>
        Repository(s.Tenant).ValidateAsync(token, at, Ct);

    private async Task SetMakerAccessEndAsync(Seeded s, DateTime end)
    {
        await using var db = Context(s.Tenant);
        await db.TenantMembers.Where(m => m.SubjectId == s.Maker).ExecuteUpdateAsync(u => u.SetProperty(m => m.AccessEndsAt, end), Ct);
    }

    [Fact]
    public async Task ANewInviteLastsItsLifetimeAndIsFoundByItsToken()
    {
        var s = await SeedAsync("create");

        var invite = await CreateAsync(s);

        invite.IsUsed.Should().BeFalse();
        invite.CreatedAt.Should().Be(Now);
        invite.ExpiresAt.Should().Be(Now + IAlertInviteRepository.Lifetime);
        (await ValidateAsync(s, invite.Token, Now)).Should().Be(new AlertInviteValidity(invite, null));
        (await CreateAsync(s)).Token.Should().NotBe(invite.Token);
    }

    [Fact]
    public async Task OnlyAMemberInForceMakesAnInvite()
    {
        var s = await SeedAsync("create-in-force");
        var stranger = await new SubjectRepository(new SuppliedContextFactory(() => Context(s.Tenant)), AccountLinkRoutes.Off, time: TimeProvider.System)
            .CreateAsync(new NewSubject("create-in-force-stranger"), Ct);
        await SetMakerAccessEndAsync(s, Now.AddDays(1));

        (await Repository(s.Tenant).CreateAsync(new NewAlertInvite(stranger, s.Channel, "view_acknowledge", Now), Ct))
            .Should().BeNull("a subject with no membership on the tenant is not a member in force");
        (await Repository(s.Tenant).CreateAsync(new NewAlertInvite(s.Maker, s.Channel, "view_acknowledge", Now.AddDays(1)), Ct))
            .Should().BeNull("a member whose access has ended is not in force");
        await using (var db = Context(s.Tenant))
            (await db.AlertInvites.AsNoTracking().CountAsync(Ct)).Should().Be(0);

        (await Repository(s.Tenant).CreateAsync(new NewAlertInvite(s.Maker, s.Channel, "view_acknowledge", Now.AddDays(1).AddSeconds(-1)), Ct))
            .Should().NotBeNull("the maker is a member in force until their end");
    }

    [Fact]
    public async Task AnInviteMadeByAMemberWhoseAccessEndsSoonerExpiresAtThatEnd()
    {
        var s = await SeedAsync("create-ending");
        var sooner = Now.AddDays(2);
        var later = Now + IAlertInviteRepository.Lifetime + TimeSpan.FromDays(1);

        await SetMakerAccessEndAsync(s, sooner);
        (await CreateAsync(s)).ExpiresAt.Should().Be(sooner);
        await SetMakerAccessEndAsync(s, later);
        (await CreateAsync(s)).ExpiresAt.Should().Be(Now + IAlertInviteRepository.Lifetime);
    }

    [Fact]
    public async Task AnInviteIsNeitherValidNorRedeemedOnceItsMakersAccessHasEnded()
    {
        var s = await SeedAsync("maker-ended");
        var invite = await CreateAsync(s);
        await SetMakerAccessEndAsync(s, Now.AddDays(1));

        (await ValidateAsync(s, invite.Token, Now.AddDays(1))).Should().Be(
            new AlertInviteValidity(invite, AlertInviteRedemption.Expired));
        (await Repository(s.Tenant).RedeemAsync(invite.Token, Guid.NewGuid(), Now.AddDays(1), Ct)).Should().Be(AlertInviteRedemption.Expired);
        (await ValidateAsync(s, invite.Token, Now.AddDays(1).AddSeconds(-1))).Refusal.Should().BeNull();
        (await Repository(s.Tenant).RedeemAsync(invite.Token, Guid.NewGuid(), Now.AddDays(1).AddSeconds(-1), Ct))
            .Should().Be(AlertInviteRedemption.Redeemed, "the maker is a member in force until their end");
    }

    [Fact]
    public async Task AnInviteWhoseMakerIsNoLongerAMemberIsNeitherValidNorRedeemed()
    {
        var s = await SeedAsync("maker-removed");
        var invite = await CreateAsync(s);
        var memberId = (await new TenantMembershipRepository(new SuppliedContextFactory(() => Context(s.Tenant)), AccountLinkRoutes.Off)
            .FindMemberAsync(s.Tenant, s.Maker, Ct))!.Id;
        (await OwnerGuardedWrites.RemoveMemberUnlessLastOwnerAsync(
                new SuppliedContextFactory(() => Context(s.Tenant)), AccountLinkRoutes.Off, s.Tenant, memberId, MembershipEndHow.Removed, Now, Ct))
            .Outcome.Should().Be(OwnerGuardedChange.Changed);

        (await ValidateAsync(s, invite.Token, Now)).Should().Be(new AlertInviteValidity(invite, AlertInviteRedemption.Expired));
        (await Repository(s.Tenant).RedeemAsync(invite.Token, Guid.NewGuid(), Now, Ct)).Should().Be(AlertInviteRedemption.Expired);
        (await ValidateAsync(s, invite.Token, Now)).Invite!.IsUsed.Should().BeFalse();
    }

    [Fact]
    public async Task AnInviteIsRedeemedOnceAndRecordsWhoUsedIt()
    {
        var s = await SeedAsync("redeem");
        var invite = await CreateAsync(s);
        var subject = Guid.NewGuid();

        (await Repository(s.Tenant).RedeemAsync(invite.Token, subject, Now, Ct)).Should().Be(AlertInviteRedemption.Redeemed);
        (await Repository(s.Tenant).RedeemAsync(invite.Token, Guid.NewGuid(), Now, Ct)).Should().Be(AlertInviteRedemption.AlreadyRedeemed);
        (await ValidateAsync(s, invite.Token, Now)).Refusal.Should().Be(AlertInviteRedemption.AlreadyRedeemed);

        await using var db = Context(s.Tenant);
        var stored = await db.AlertInvites.AsNoTracking().SingleAsync(i => i.Id == invite.Id, Ct);
        stored.IsUsed.Should().BeTrue();
        stored.UsedBy.Should().Be(subject);
    }

    [Fact]
    public async Task AnExpiredOrUnknownInviteIsNotRedeemedAndASubjectIsNeeded()
    {
        var s = await SeedAsync("refuse");
        var invite = await CreateAsync(s);
        var repository = Repository(s.Tenant);

        (await repository.ValidateAsync(invite.Token, invite.ExpiresAt.AddSeconds(1), Ct)).Refusal.Should().Be(AlertInviteRedemption.Expired);
        (await repository.RedeemAsync(invite.Token, Guid.NewGuid(), invite.ExpiresAt.AddSeconds(1), Ct)).Should().Be(AlertInviteRedemption.Expired);
        (await repository.RedeemAsync("no-such-token", Guid.NewGuid(), Now, Ct)).Should().Be(AlertInviteRedemption.NotFound);
        (await repository.RedeemAsync(invite.Token, null, Now, Ct)).Should().Be(AlertInviteRedemption.NoSubject);
        (await repository.ValidateAsync(invite.Token, Now, Ct)).Invite!.IsUsed.Should().BeFalse();
    }

    [Fact]
    public async Task AnUnredeemedInviteIsRevokedAndARedeemedOneStays()
    {
        var s = await SeedAsync("revoke");
        var open = await CreateAsync(s);
        var used = await CreateAsync(s);
        await Repository(s.Tenant).RedeemAsync(used.Token, Guid.NewGuid(), Now, Ct);

        (await Repository(s.Tenant).RevokeAsync(open.Id, Ct)).Should().Be(AlertInviteRevocation.Revoked);
        (await Repository(s.Tenant).RevokeAsync(used.Id, Ct)).Should().Be(AlertInviteRevocation.AlreadyRedeemed);
        (await Repository(s.Tenant).RevokeAsync(open.Id, Ct)).Should().Be(AlertInviteRevocation.NotFound);

        (await ExistsAsync(s, open.Id)).Should().BeFalse();
        (await ExistsAsync(s, used.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task ARedeemThatLosesARaceWithADeletionAnswersAsAMissingInvite()
    {
        var s = await SeedAsync("redeem-race");
        await CreateAsync(s);
        var invite = await CreateAsync(s);

        var outcome = await RacingRepository(s.Tenant, invite.Id).RedeemAsync(invite.Token, Guid.NewGuid(), Now, Ct);

        outcome.Should().Be(AlertInviteRedemption.NotFound);
        (await ExistsAsync(s, invite.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task ARevokeThatLosesARaceWithADeletionAnswersAsAMissingInvite()
    {
        var s = await SeedAsync("revoke-race");
        var invite = await CreateAsync(s);

        var outcome = await RacingRepository(s.Tenant, invite.Id).RevokeAsync(invite.Id, Ct);

        outcome.Should().Be(AlertInviteRevocation.NotFound);
        (await ExistsAsync(s, invite.Id)).Should().BeFalse();
    }

    private async Task<T> OnUnitAsync<T>(Seeded s, Func<AlertInviteRepository, CancellationToken, Task<T>> work)
    {
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(new SuppliedContextFactory(() => Context(Guid.Empty)), s.Tenant);
        var repository = new AlertInviteRepository(unit);
        return await unit.CommitAsync(async ct =>
        {
            var result = await work(repository, ct);
            await unit.Context.SaveChangesAsync(ct);
            return result;
        });
    }

    private async Task<AlertInviteEntity> MadeByAsync(Seeded s, Guid maker, DateTime? expires = null, bool used = false)
    {
        var invite = new AlertInviteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = s.Tenant,
            CreatedBy = maker,
            Token = Guid.NewGuid().ToString("N"),
            AlertRuleChannelId = s.Channel,
            PermissionScope = "view_acknowledge",
            IsUsed = used,
            ExpiresAt = expires ?? Now.AddDays(3),
            CreatedAt = Now,
        };
        await using var db = Context(s.Tenant);
        db.AlertInvites.Add(invite);
        await db.SaveChangesAsync(Ct);
        return invite;
    }

    [Fact]
    public async Task AnInviteWithNoSuchTokenIsNotFound()
    {
        var s = await SeedAsync("find-none");

        (await ValidateAsync(s, "no-such-token", Now)).Should().Be(new AlertInviteValidity(null, AlertInviteRedemption.NotFound));
    }

    [Fact]
    public async Task AnInviteIsRedeemableUpToItsExpiryInstant()
    {
        var s = await SeedAsync("expiry-edge");
        var invite = await CreateAsync(s);

        (await ValidateAsync(s, invite.Token, invite.ExpiresAt)).Refusal.Should().BeNull();
        (await Repository(s.Tenant).RedeemAsync(invite.Token, Guid.NewGuid(), invite.ExpiresAt, Ct)).Should().Be(AlertInviteRedemption.Redeemed);
    }

    [Fact]
    public async Task TokensAreUrlSafe()
    {
        var s = await SeedAsync("token-shape");

        for (var i = 0; i < 40; i++)
            (await CreateAsync(s)).Token.Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
    }

    [Fact]
    public async Task TheStopOfAMakersInvitesDeletesOnlyTheirLiveUnredeemedOnesOnThatTenant()
    {
        var s = await SeedAsync("stop");
        var other = await SeedAsync("stop-other");
        var maker = Guid.NewGuid();
        var live = await MadeByAsync(s, maker);
        var used = await MadeByAsync(s, maker, used: true);
        var expired = await MadeByAsync(s, maker, expires: Now.AddSeconds(-1));
        var expiring = await MadeByAsync(s, maker, expires: Now);
        var others = await MadeByAsync(s, Guid.NewGuid());
        var elsewhere = await MadeByAsync(other, maker);

        await OnUnitAsync(s, async (r, ct) =>
        {
            await r.DeleteLiveMadeByAsync(maker, Now, ct);
            return 0;
        });

        (await ExistsAsync(s, live.Id)).Should().BeFalse();
        foreach (var kept in new[] { used, expired, expiring, others })
            (await ExistsAsync(s, kept.Id)).Should().BeTrue();
        (await ExistsAsync(other, elsewhere.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task CappingLowersTheExpiryOfOnlyTheMakersLaterLiveInvites()
    {
        var s = await SeedAsync("cap");
        var other = await SeedAsync("cap-other");
        var maker = Guid.NewGuid();
        var end = Now.AddDays(1);
        var later = await MadeByAsync(s, maker, expires: Now.AddDays(5));
        var sooner = await MadeByAsync(s, maker, expires: Now.AddHours(1));
        var atEnd = await MadeByAsync(s, maker, expires: end);
        var used = await MadeByAsync(s, maker, expires: Now.AddDays(5), used: true);
        var others = await MadeByAsync(s, Guid.NewGuid(), expires: Now.AddDays(5));
        var elsewhere = await MadeByAsync(other, maker, expires: Now.AddDays(5));

        await OnUnitAsync(s, async (r, ct) =>
        {
            await r.CapLiveMadeByAsync(maker, end, ct);
            return 0;
        });

        async Task<DateTime> ExpiryAsync(Seeded site, Guid id)
        {
            await using var db = Context(site.Tenant);
            return await db.AlertInvites.AsNoTracking().Where(i => i.Id == id).Select(i => i.ExpiresAt).SingleAsync(Ct);
        }

        (await ExpiryAsync(s, later.Id)).Should().Be(end);
        (await ExpiryAsync(s, sooner.Id)).Should().Be(Now.AddHours(1));
        (await ExpiryAsync(s, atEnd.Id)).Should().Be(end);
        (await ExpiryAsync(s, used.Id)).Should().Be(Now.AddDays(5));
        (await ExpiryAsync(s, others.Id)).Should().Be(Now.AddDays(5));
        (await ExpiryAsync(other, elsewhere.Id)).Should().Be(Now.AddDays(5));
    }
}
