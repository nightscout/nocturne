using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// What a member made that outlives them, on PostgreSQL under the runtime role: the alert invites they
/// made are deleted when they are removed or their account is deleted, and the guest sessions cached
/// on the grants they owned stop resolving once their account is deleted.
/// </summary>
[Trait("Category", "Integration")]
public class MadeAlertInvitePostgresTests(MadeAlertInvitePostgresTests.Database database)
    : IClassFixture<MadeAlertInvitePostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("made_alert_invite");

    private sealed record Seeded(Guid Tenant, Guid Owner, Guid Maker, Guid Other, Guid Channel);

    private NocturneDbContext Context(Guid tenant, Guid? actor = null, IInterceptor? interceptor = null)
    {
        var context = TestContexts.Context(database.AppConnectionString, interceptors: interceptor is null ? null : [interceptor])
            .ActingAs(actor is { } subject ? new TestAuditActor { SubjectId = subject } : null);
        context.TenantId = tenant;
        return context;
    }

    private SuppliedContextFactory Contexts(Guid tenant, Guid? actor = null) => new(() => Context(tenant, actor));

    /// <summary>
    /// Contexts that run <paramref name="first"/> to its commit, once, just before the first of their commands
    /// that writes <c>alert_invites</c>, as a write on another connection that commits between this caller's
    /// reads and its write does.
    /// </summary>
    private SuppliedContextFactory Racing(Guid tenant, Func<Task> first, Guid? actor = null)
    {
        var hook = new BeforeStatement(BeforeStatement.WriteOf("alert_invites"), 1, first, readers: true);
        return new(() => Context(tenant, actor, hook));
    }

    /// <summary>
    /// Contexts that run <paramref name="first"/> just before their insert of an alert invite, as a write on another
    /// connection that starts between a create's check and its insert does. <paramref name="first"/> gives it
    /// <see cref="LockWait"/> to commit, and it may still be waiting on the create's lock when the create goes on.
    /// </summary>
    private SuppliedContextFactory Creating(Guid tenant, Func<Task> first)
    {
        var hook = new BeforeStatement(
            command => command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("alert_invites", StringComparison.Ordinal),
            1, first, readers: true);
        return new(() => Context(tenant, interceptor: hook));
    }

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

    private static string TokenOf(Guid invite) => $"token-{invite:N}";

    private async Task<AlertInviteEntity?> StoredAsync(Seeded s, Guid invite)
    {
        await using var db = Context(s.Tenant);
        return await db.AlertInvites.AsNoTracking().SingleOrDefaultAsync(i => i.Id == invite, Ct);
    }

    private async Task<Seeded> SeedAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "made-alert-invite");
        }

        var contexts = Contexts(tenant);
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        await members.SeedRolesAsync(tenant, Ct);
        var caretaker = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Caretaker, Ct))!.Value;
        var owner = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Owner, Ct))!.Value;
        var subjects = new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System);
        var ownerSubject = await subjects.CreateAsync(new NewSubject($"{slug}-owner"), Ct);
        var maker = await subjects.CreateAsync(new NewSubject($"{slug}-maker"), Ct);
        var other = await subjects.CreateAsync(new NewSubject($"{slug}-other"), Ct);
        (await members.AddMemberAsync(new NewTenantMember(tenant, ownerSubject, [owner]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();
        (await members.AddMemberAsync(new NewTenantMember(tenant, maker, [caretaker]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();
        (await members.AddMemberAsync(new NewTenantMember(tenant, other, [caretaker]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();

        var rule = Guid.CreateVersion7();
        var channel = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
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
        }

        return new Seeded(tenant, ownerSubject, maker, other, channel);
    }

    private async Task<Guid> AlertInviteAsync(
        Seeded s, Guid maker, bool used = false, TimeSpan? expiresIn = null)
    {
        var id = Guid.CreateVersion7();
        await using var db = Context(s.Tenant);
        db.AlertInvites.Add(new AlertInviteEntity
        {
            Id = id,
            TenantId = s.Tenant,
            CreatedBy = maker,
            Token = TokenOf(id),
            AlertRuleChannelId = s.Channel,
            IsUsed = used,
            UsedBy = used ? s.Other : null,
            ExpiresAt = Now.UtcDateTime + (expiresIn ?? TimeSpan.FromDays(7)),
            CreatedAt = Now.UtcDateTime,
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<HashSet<Guid>> StoredInvitesAsync(Seeded s)
    {
        await using var db = Context(s.Tenant);
        return (await db.AlertInvites.AsNoTracking().Select(i => i.Id).ToListAsync(Ct)).ToHashSet();
    }

    private static GrantRevocationService Revocation(GuestSessionCacheService? cache = null) =>
        new(cache ?? new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions()));

    private TenantService TenantService(SuppliedContextFactory contexts) => new(
        contexts,
        new TenantRepository(contexts),
        new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
        new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new OperatorConfiguration()),
        Mock.Of<IHttpClientFactory>(),
        Mock.Of<ITenantRoleService>(),
        Revocation(),
        new FakeTimeProvider(Now),
        Mock.Of<ILogger<TenantService>>(),
        AccountLinkRoutes.Off, InertTeamStaff.Announcer(), new ConfiguredOidcProviderIds());

    private SubjectDeletion Deletion(GuestSessionCacheService cache, Guid actor)
    {
        var contexts = Contexts(Guid.Empty);
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = actor,
        };
        var audit = new AuthAuditService(
            contexts,
            new HttpContextAccessor { HttpContext = httpContext },
            new AuditContext(),
            NullLogger<AuthAuditService>.Instance);
        return new SubjectDeletion(
            contexts,
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            AccountLinkRoutes.Off,
            Revocation(cache),
            audit,
            new FakeTimeProvider(Now),
            InertTeamStaff.Announcer(),
            InertTeamStaff.Sites(),
            NullLogger<SubjectDeletion>.Instance);
    }

    [Fact]
    public async Task RemovingAMemberDeletesTheLiveAlertInvitesTheyMadeAndNoOthers()
    {
        var s = await SeedAsync("removal");
        var first = await AlertInviteAsync(s, s.Maker);
        var second = await AlertInviteAsync(s, s.Maker, expiresIn: TimeSpan.FromMinutes(5));
        var redeemed = await AlertInviteAsync(s, s.Maker, used: true);
        var expired = await AlertInviteAsync(s, s.Maker, expiresIn: TimeSpan.FromDays(-1));
        var others = await AlertInviteAsync(s, s.Other);
        var owners = await AlertInviteAsync(s, s.Owner);

        (await TenantService(Contexts(s.Tenant, s.Owner)).RemoveMemberAsync(s.Tenant, s.Maker)).Ok.Should().BeTrue();

        var stored = await StoredInvitesAsync(s);
        stored.Should().NotContain([first, second], "an invite a removed member made is no longer redeemable");
        stored.Should().Contain([redeemed, expired, others, owners]);
    }

    [Fact]
    public async Task ARefusedRemovalStagesNoAlertInviteDeletionAndLeavesTheInviteStanding()
    {
        var s = await SeedAsync("refused");
        var made = await AlertInviteAsync(s, s.Owner);

        await using (var unit = await DbUnitOfWork.OpenForTenantAsync(Contexts(s.Tenant), s.Tenant))
        {
            var members = new TenantMembershipRepository(unit, AccountLinkRoutes.Off);
            var lastOwner = (await members.FindMemberAsync(s.Tenant, s.Owner, Ct))!;
            await unit.CommitAsync(async ct =>
            {
                var (outcome, _) = await MembershipRemoval.StageAsync(
                    unit, members, Revocation(), s.Tenant, lastOwner, MembershipEndHow.Removed, Now.UtcDateTime, ct);

                outcome.Should().NotBe(OwnerGuardedChange.Changed);
                unit.Context.ChangeTracker.Entries<AlertInviteEntity>()
                    .Should().NotContain(e => e.State == EntityState.Deleted, "a refused removal takes back what it staged");
                await unit.Context.SaveChangesAsync(ct);
            });
        }

        (await StoredInvitesAsync(s)).Should().Contain(made);
    }

    [Fact]
    public async Task SettingAMembersAccessEndCapsTheExpiryOfTheLiveAlertInvitesTheyMadeAndNoOthers()
    {
        var s = await SeedAsync("cap");
        var end = Now.UtcDateTime.AddDays(2);
        var longLived = await AlertInviteAsync(s, s.Maker);
        var soonerAnyway = await AlertInviteAsync(s, s.Maker, expiresIn: TimeSpan.FromHours(1));
        var redeemed = await AlertInviteAsync(s, s.Maker, used: true);
        var others = await AlertInviteAsync(s, s.Other);
        var memberId = (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).FindMemberAsync(s.Tenant, s.Maker, Ct))!.Id;

        (await TenantService(Contexts(s.Tenant, s.Owner)).SetMemberAccessEndAsync(s.Tenant, memberId, end, Now.UtcDateTime))
            .Should().Be(OwnerGuardedChange.Changed);

        var expiries = await ExpiriesAsync(s);
        expiries[longLived].Should().Be(end);
        expiries[soonerAnyway].Should().Be(Now.UtcDateTime.AddHours(1), "a cap only lowers");
        expiries[redeemed].Should().Be(Now.UtcDateTime.AddDays(7));
        expiries[others].Should().Be(Now.UtcDateTime.AddDays(7));
    }

    [Fact]
    public async Task OfTwoRedeemsOfOneInviteOneIsRedeemedAndTheOtherAnswersAsAlreadyRedeemed()
    {
        var s = await SeedAsync("redeem-race");
        var invite = await AlertInviteAsync(s, s.Maker);
        AlertInviteRedemption? first = null;
        var racing = new AlertInviteRepository(Racing(s.Tenant, async () =>
            first = await new AlertInviteRepository(Contexts(s.Tenant)).RedeemAsync(TokenOf(invite), s.Other, Now.UtcDateTime, Ct)));

        var second = await racing.RedeemAsync(TokenOf(invite), s.Owner, Now.UtcDateTime, Ct);

        first.Should().Be(AlertInviteRedemption.Redeemed);
        second.Should().Be(AlertInviteRedemption.AlreadyRedeemed);
        (await StoredAsync(s, invite))!.UsedBy.Should().Be(s.Other, "the redeem that lost the race records nothing");
    }

    [Fact]
    public async Task ARevokeThatMeetsARedeemCommittedAfterItsReadLeavesTheRedeemedInviteAndAnswersAsRedeemed()
    {
        var s = await SeedAsync("revoke-race");
        var invite = await AlertInviteAsync(s, s.Maker);
        var racing = new AlertInviteRepository(Racing(s.Tenant, async () =>
            (await new AlertInviteRepository(Contexts(s.Tenant)).RedeemAsync(TokenOf(invite), s.Other, Now.UtcDateTime, Ct))
                .Should().Be(AlertInviteRedemption.Redeemed)));

        (await racing.RevokeAsync(invite, Ct)).Should().Be(AlertInviteRevocation.AlreadyRedeemed);

        (await StoredAsync(s, invite)).Should().BeEquivalentTo(new { IsUsed = true, UsedBy = (Guid?)s.Other });
    }

    [Fact]
    public async Task ARemovalWhoseAlertInviteIsRevokedBeforeItsDeleteStillRemovesTheMember()
    {
        var s = await SeedAsync("removal-revoke-race");
        var invite = await AlertInviteAsync(s, s.Maker);
        var racing = Racing(s.Tenant, async () =>
            (await new AlertInviteRepository(Contexts(s.Tenant)).RevokeAsync(invite, Ct)).Should().Be(AlertInviteRevocation.Revoked),
            s.Owner);

        (await TenantService(racing).RemoveMemberAsync(s.Tenant, s.Maker)).Ok.Should().BeTrue();

        (await StoredAsync(s, invite)).Should().BeNull();
        (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).FindMemberAsync(s.Tenant, s.Maker, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task AnAccessEndWhoseAlertInviteIsRevokedBeforeItsCapIsStillSet()
    {
        var s = await SeedAsync("cap-revoke-race");
        var invite = await AlertInviteAsync(s, s.Maker);
        var memberId = (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).FindMemberAsync(s.Tenant, s.Maker, Ct))!.Id;
        var end = Now.UtcDateTime.AddDays(2);
        var racing = Racing(s.Tenant, async () =>
            (await new AlertInviteRepository(Contexts(s.Tenant)).RevokeAsync(invite, Ct)).Should().Be(AlertInviteRevocation.Revoked),
            s.Owner);

        (await TenantService(racing).SetMemberAccessEndAsync(s.Tenant, memberId, end, Now.UtcDateTime)).Should().Be(OwnerGuardedChange.Changed);

        (await StoredAsync(s, invite)).Should().BeNull();
        (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).FindMemberAsync(s.Tenant, s.Maker, Ct))!
            .AccessEndsAt.Should().Be(end);
    }

    [Fact]
    public async Task ARemovalKeepsAnAlertInviteRedeemedBeforeItsDeleteRuns()
    {
        var s = await SeedAsync("removal-redeem-race");
        var invite = await AlertInviteAsync(s, s.Maker);
        var racing = Racing(s.Tenant, async () =>
            (await new AlertInviteRepository(Contexts(s.Tenant)).RedeemAsync(TokenOf(invite), s.Other, Now.UtcDateTime, Ct))
                .Should().Be(AlertInviteRedemption.Redeemed),
            s.Owner);

        (await TenantService(racing).RemoveMemberAsync(s.Tenant, s.Maker)).Ok.Should().BeTrue();

        (await StoredAsync(s, invite)).Should().BeEquivalentTo(
            new { IsUsed = true, UsedBy = (Guid?)s.Other }, "a redeemed invite has done its work, whenever its redeem committed");
    }

    [Fact]
    public async Task ACreateThatMeetsARemovalBetweenItsCheckAndItsInsertLeavesNoLiveInvite()
    {
        var s = await SeedAsync("create-removal-race");
        Task<MemberRemovalResult>? removal = null;
        var creating = new AlertInviteRepository(Creating(s.Tenant, async () =>
        {
            removal = Task.Run(() => TenantService(Contexts(s.Tenant, s.Owner)).RemoveMemberAsync(s.Tenant, s.Maker, Ct));
            await Task.WhenAny(removal, Task.Delay(LockWait));
        }));

        await creating.CreateAsync(new NewAlertInvite(s.Maker, s.Channel, "view_acknowledge", Now.UtcDateTime), Ct);

        (await removal!.WaitAsync(Eventually.DefaultPatience)).Ok.Should().BeTrue();
        (await StoredInvitesAsync(s)).Should().BeEmpty(
            "a removal either commits before the create's check, which refuses it, or waits and stops the invite");
    }

    [Fact]
    public async Task ACreateThatMeetsALoweredEndBetweenItsCheckAndItsInsertExpiresByTheNewEnd()
    {
        var s = await SeedAsync("create-cap-race");
        var memberId = (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).FindMemberAsync(s.Tenant, s.Maker, Ct))!.Id;
        var end = Now.UtcDateTime.AddDays(2);
        Task<OwnerGuardedChange>? lowering = null;
        var creating = new AlertInviteRepository(Creating(s.Tenant, async () =>
        {
            lowering = Task.Run(() => TenantService(Contexts(s.Tenant, s.Owner)).SetMemberAccessEndAsync(s.Tenant, memberId, end, Now.UtcDateTime));
            await Task.WhenAny(lowering, Task.Delay(LockWait));
        }));

        var created = await creating.CreateAsync(new NewAlertInvite(s.Maker, s.Channel, "view_acknowledge", Now.UtcDateTime), Ct);

        (await lowering!.WaitAsync(Eventually.DefaultPatience)).Should().Be(OwnerGuardedChange.Changed);
        created.Should().NotBeNull("the maker is still a member in force until the new end");
        (await StoredAsync(s, created!.Id))!.ExpiresAt.Should().BeOnOrBefore(end, "an invite lasts no longer than its maker's access");
    }

    private async Task<Dictionary<Guid, DateTime>> ExpiriesAsync(Seeded s)
    {
        await using var db = Context(s.Tenant);
        return await db.AlertInvites.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.ExpiresAt, Ct);
    }

    [Fact]
    public async Task DeletingAnAccountDeletesTheLiveAlertInvitesTheyMadeAndNoOthers()
    {
        var s = await SeedAsync("deletion");
        var made = await AlertInviteAsync(s, s.Maker);
        var redeemed = await AlertInviteAsync(s, s.Maker, used: true);
        var others = await AlertInviteAsync(s, s.Other);

        var outcome = await Deletion(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), s.Owner)
            .DeleteAsync(s.Maker, evenLastOwner: false, Ct);

        outcome.Change.Should().BeOfType<SubjectChange.Changed>();
        var stored = await StoredInvitesAsync(s);
        stored.Should().NotContain(made);
        stored.Should().Contain(others);
        stored.Should().Contain(redeemed, "a redeemed invite has done its work");
    }

    [Fact]
    public async Task DeletingAnAccountEvictsTheCachedGuestSessionsOfTheGrantsItOwned()
    {
        var s = await SeedAsync("guest-session");
        var cache = new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions()));
        var owned = await GuestLinkAsync(s, s.Maker);
        var others = await GuestLinkAsync(s, s.Other);
        Warm(cache, s, owned, s.Maker);
        Warm(cache, s, others, s.Other);

        (await Deletion(cache, s.Owner).DeleteAsync(s.Maker, evenLastOwner: false, Ct)).Change.Should().BeOfType<SubjectChange.Changed>();

        cache.TryGet(s.Tenant, owned, out _).Should().BeFalse("the cascade removed the grant, so its cached session must not resolve");
        cache.TryGet(s.Tenant, others, out var kept).Should().BeTrue();
        kept.Should().NotBeNull();
    }

    private async Task<Guid> GuestLinkAsync(Seeded s, Guid dataOwner)
    {
        await using var db = Context(s.Tenant);
        var id = Guid.CreateVersion7();
        db.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = id,
            TenantId = s.Tenant,
            SubjectId = dataOwner,
            GrantType = OAuthGrantTypes.Guest,
            Scopes = [Scope.GlucoseRead],
            Label = "guest",
            TokenHash = $"hash-{id:N}",
            ExpiresAt = Now.UtcDateTime.AddDays(1),
            CreatedBySubjectId = s.Owner,
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private static void Warm(GuestSessionCacheService cache, Seeded s, Guid grant, Guid dataOwner) =>
        cache.Set(s.Tenant, grant, new GuestSessionInfo(grant, s.Tenant, dataOwner, [Scope.GlucoseRead], "guest", Now.UtcDateTime.AddDays(1)));
}
