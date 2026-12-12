using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="AlertInviteRepository"/> on PostgreSQL under the runtime role: an invite lasts its lifetime
/// and is redeemed once, and a redeem or revoke that loses a race with a deletion of the invite answers
/// as for a missing invite instead of failing the save.
/// </summary>
[Trait("Category", "Integration")]
public class AlertInviteRepositoryPostgresTests(AlertInviteRepositoryPostgresTests.Database database)
    : IClassFixture<AlertInviteRepositoryPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("alert_invite_repository");

    private sealed record Seeded(Guid Tenant, Guid Channel);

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
        return new Seeded(tenant, channel);
    }

    private AlertInviteRepository Repository(Guid tenant) => new(new SuppliedContextFactory(() => Context(tenant)));

    /// <summary>
    /// A repository whose contexts delete invite <paramref name="id"/> on another connection just before
    /// their first save, as a removal that commits between the read and the write does.
    /// </summary>
    private AlertInviteRepository RacingRepository(Guid tenant, Guid id) => new(new SuppliedContextFactory(() =>
    {
        var db = Context(tenant);
        db.SavingChanges += (_, _) =>
        {
            using var other = Context(tenant);
            other.AlertInvites.Where(i => i.Id == id).ExecuteDelete();
        };
        return db;
    }));

    private async Task<bool> ExistsAsync(Seeded s, Guid id)
    {
        await using var db = Context(s.Tenant);
        return await db.AlertInvites.AsNoTracking().AnyAsync(i => i.Id == id, Ct);
    }

    private Task<AlertInviteRecord> CreateAsync(Seeded s, DateTime? now = null) =>
        Repository(s.Tenant).CreateAsync(new NewAlertInvite(Guid.NewGuid(), s.Channel, "view_acknowledge", now ?? Now), Ct);

    [Fact]
    public async Task ANewInviteLastsItsLifetimeAndIsFoundByItsToken()
    {
        var s = await SeedAsync("create");

        var invite = await CreateAsync(s);

        invite.IsUsed.Should().BeFalse();
        invite.CreatedAt.Should().Be(Now);
        invite.ExpiresAt.Should().Be(Now + IAlertInviteRepository.Lifetime);
        (await Repository(s.Tenant).FindByTokenAsync(invite.Token, Ct)).Should().Be(invite);
        (await CreateAsync(s)).Token.Should().NotBe(invite.Token);
    }

    [Fact]
    public async Task AnInviteIsRedeemedOnceAndRecordsWhoUsedIt()
    {
        var s = await SeedAsync("redeem");
        var invite = await CreateAsync(s);
        var subject = Guid.NewGuid();

        (await Repository(s.Tenant).RedeemAsync(invite.Token, subject, Now, Ct)).Should().Be(AlertInviteRedemption.Redeemed);
        (await Repository(s.Tenant).RedeemAsync(invite.Token, Guid.NewGuid(), Now, Ct)).Should().Be(AlertInviteRedemption.AlreadyRedeemed);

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

        (await repository.RedeemAsync(invite.Token, Guid.NewGuid(), invite.ExpiresAt.AddSeconds(1), Ct)).Should().Be(AlertInviteRedemption.Expired);
        (await repository.RedeemAsync("no-such-token", Guid.NewGuid(), Now, Ct)).Should().Be(AlertInviteRedemption.NotFound);
        (await repository.RedeemAsync(invite.Token, null, Now, Ct)).Should().Be(AlertInviteRedemption.NoSubject);
        (await repository.FindByTokenAsync(invite.Token, Ct))!.IsUsed.Should().BeFalse();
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

    private async Task<T> OnUnitAsync<T>(Seeded s, Func<AlertInviteRepository, CancellationToken, Task<T>> work, bool save = true)
    {
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(new SuppliedContextFactory(() => Context(Guid.Empty)), s.Tenant);
        var repository = new AlertInviteRepository(unit);
        return await unit.CommitAsync(async ct =>
        {
            var result = await work(repository, ct);
            if (save)
                await unit.Context.SaveChangesAsync(ct);
            return result;
        });
    }

    private async Task<AlertInviteRecord> MadeByAsync(Seeded s, Guid maker, DateTime? expires = null, bool used = false)
    {
        var invite = await Repository(s.Tenant).CreateAsync(new NewAlertInvite(maker, s.Channel, "view_acknowledge", Now), Ct);
        await using var db = Context(s.Tenant);
        await db.AlertInvites.Where(i => i.Id == invite.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.ExpiresAt, expires ?? Now.AddDays(3)).SetProperty(i => i.IsUsed, used), Ct);
        return invite;
    }

    [Fact]
    public async Task AnInviteWithNoSuchTokenIsNotFound()
    {
        var s = await SeedAsync("find-none");

        (await Repository(s.Tenant).FindByTokenAsync("no-such-token", Ct)).Should().BeNull();
    }

    [Fact]
    public async Task AnInviteIsRedeemableUpToItsExpiryInstant()
    {
        var s = await SeedAsync("expiry-edge");
        var invite = await CreateAsync(s);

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
    public async Task StagingTheStopOfAMakersInvitesDeletesOnlyTheirLiveUnredeemedOnesOnThatTenant()
    {
        var s = await SeedAsync("stage");
        var other = await SeedAsync("stage-other");
        var maker = Guid.NewGuid();
        var live = await MadeByAsync(s, maker);
        var used = await MadeByAsync(s, maker, used: true);
        var expired = await MadeByAsync(s, maker, expires: Now.AddSeconds(-1));
        var expiring = await MadeByAsync(s, maker, expires: Now);
        var others = await MadeByAsync(s, Guid.NewGuid());
        var elsewhere = await MadeByAsync(other, maker);

        var staged = await OnUnitAsync(s, (r, ct) => r.StageRevokeLiveMadeByAsync(maker, Now, ct));

        staged.Should().BeEquivalentTo([live.Id]);
        (await ExistsAsync(s, live.Id)).Should().BeFalse();
        foreach (var kept in new[] { used, expired, expiring, others })
            (await ExistsAsync(s, kept.Id)).Should().BeTrue();
        (await ExistsAsync(other, elsewhere.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task UnstagingTheStopTakesTheStagedDeletionsBackBeforeTheSave()
    {
        var s = await SeedAsync("unstage");
        var maker = Guid.NewGuid();
        var live = await MadeByAsync(s, maker);

        await OnUnitAsync(s, async (r, ct) =>
        {
            r.UnstageRevokeLiveMadeBy(await r.StageRevokeLiveMadeByAsync(maker, Now, ct));
            return 0;
        });

        (await ExistsAsync(s, live.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task CappingLowersTheExpiryOfOnlyTheMakersLaterLiveInvitesAndSkipsOnesStagedForDeletion()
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

    [Fact]
    public async Task CappingLeavesAnInviteStagedForDeletionToBeDeleted()
    {
        var s = await SeedAsync("cap-staged");
        var maker = Guid.NewGuid();
        var live = await MadeByAsync(s, maker, expires: Now.AddDays(5));

        await OnUnitAsync(s, async (r, ct) =>
        {
            await r.StageRevokeLiveMadeByAsync(maker, Now, ct);
            await r.CapLiveMadeByAsync(maker, Now.AddDays(1), ct);
            return 0;
        });

        (await ExistsAsync(s, live.Id)).Should().BeFalse();
    }
}
