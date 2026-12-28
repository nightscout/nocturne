using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// A member invite lives only while its maker is a member in force, on PostgreSQL under the runtime
/// role: removing the maker revokes the invites they made and audits each, an accept is refused when
/// its maker has been removed or their access has ended, and an invite made by a member in force or
/// by an owner is accepted as before. One is stored only while its maker is a member in force, whichever of
/// its creation and a removal or a lowered end commits first.
/// </summary>
[Trait("Category", "Integration")]
public class MemberInviteMakerPostgresTests(MemberInviteMakerPostgresTests.Database database)
    : IClassFixture<MemberInviteMakerPostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("member_invite_maker");

    private sealed record Seeded(Guid Tenant, Guid Owner, Guid Maker, Guid Joiner, Guid CaretakerRole, Guid AdminRole);

    private sealed record AuditRow(string EventType, Guid? Target, string? Details)
    {
        public string? Invite
        {
            get
            {
                if (Details is null)
                    return null;
                using var document = JsonDocument.Parse(Details);
                return document.RootElement.TryGetProperty("invite", out var value) ? value.GetString() : null;
            }
        }
    }

    private NocturneDbContext Context(Guid tenant, Guid? actor, IInterceptor? interceptor = null)
    {
        var context = TestContexts.Context(database.AppConnectionString, interceptors: interceptor is null ? null : [interceptor])
            .ActingAs(actor is { } subject ? new TestAuditActor { SubjectId = subject } : null);
        context.TenantId = tenant;
        return context;
    }

    private SuppliedContextFactory Contexts(Guid tenant, Guid? actor = null) => new(() => Context(tenant, actor));

    /// <summary>
    /// Contexts that start <paramref name="contender"/> just before the first of their commands that
    /// <paramref name="matches"/>, and go on once it waits for a lock they hold, or has finished because they hold
    /// none it needs.
    /// </summary>
    private SuppliedContextFactory Interrupted(Guid tenant, Func<DbCommand, bool> matches, Func<Task> contender, Guid? actor = null)
    {
        var hook = new BeforeStatement(
            matches, 1,
            async () =>
            {
                var started = Task.Run(contender);
                await Task.WhenAny(started, PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, started));
            },
            readers: true);
        return new(() => Context(tenant, actor, hook));
    }

    private static readonly Func<DbCommand, bool> InviteInsert = command =>
        command.CommandText.Contains("INSERT INTO member_invites", StringComparison.Ordinal);

    private static string NewToken() => $"token-{Guid.NewGuid():N}";

    private static NewMemberInvite NewInvite(Seeded s, Guid maker, string token, Guid? role = null, DateTime? accessEndsAt = null) => new(
        s.Tenant, maker, HashUtils.Sha256Hex(token), [role ?? s.CaretakerRole], null, null, false,
        Now.UtcDateTime.AddDays(7), null, Now.UtcDateTime, accessEndsAt);

    private Task<MemberInviteCreation> CreateAsync(NewMemberInvite invite) =>
        new MemberInviteRepository(Contexts(invite.TenantId)).CreateAsync(invite, maker: null, Ct);

    private async Task<IReadOnlyList<MemberInviteRecord>> StoredInvitesAsync(Seeded s) =>
        await new MemberInviteRepository(Contexts(s.Tenant)).GetForTenantAsync(s.Tenant, Ct);

    private Task<MemberRemovalResult> RemoveMakerAsync(Seeded s) =>
        TenantService(Contexts(s.Tenant, s.Owner)).RemoveMemberAsync(s.Tenant, s.Maker, allows: null, caller: null, Ct);

    private async Task RejoinAsync(Seeded s) =>
        (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).AddMemberAsync(
            new NewTenantMember(s.Tenant, s.Maker, [s.CaretakerRole]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();

    private async Task<OwnerGuardedChange> EndMakersAccessAsync(SuppliedContextFactory contexts, Seeded s, DateTime end)
    {
        var memberId = (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).FindMemberAsync(s.Tenant, s.Maker, Ct))!.Id;
        return await TenantService(contexts).SetMemberAccessEndAsync(s.Tenant, memberId, end, Now.UtcDateTime, allows: null, Ct);
    }

    private static void ShouldBeRefused(MemberInviteCreation creation, MemberInviteCreationRefusal refusal) =>
        creation.Should().Be(new MemberInviteCreation(null, refusal));

    private async Task<Seeded> SeedAsync(string slug, DateTime? makerAccessEndsAt = null, bool makerJoins = true)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "invite-maker-test");
        }

        var contexts = Contexts(tenant);
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        await members.SeedRolesAsync(tenant, Ct);
        var caretaker = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Caretaker, Ct))!.Value;
        var owner = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Owner, Ct))!.Value;
        var admin = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Admin, Ct))!.Value;
        var subjects = new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System);
        var ownerSubject = await subjects.CreateAsync(new NewSubject($"{slug}-owner"), Ct);
        var maker = await subjects.CreateAsync(new NewSubject($"{slug}-maker"), Ct);
        var joiner = await subjects.CreateAsync(new NewSubject($"{slug}-joiner"), Ct);
        (await members.AddMemberAsync(new NewTenantMember(tenant, ownerSubject, [owner]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();
        if (makerJoins)
        {
            (await members.AddMemberAsync(
                new NewTenantMember(tenant, maker, [admin], AccessEndsAt: makerAccessEndsAt) { How = MembershipJoinHow.Direct, By = null }, Ct))
                .Should().BeTrue();
        }

        return new Seeded(tenant, ownerSubject, maker, joiner, caretaker, admin);
    }

    private static GrantRevocationService Revocation() =>
        new(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions()));

    private static MemberInviteService InviteService(SuppliedContextFactory contexts, ITenantMembershipRepository? members = null) => new(
        members ?? new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
        new MemberInviteRepository(contexts),
        new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
        Mock.Of<IJwtService>(),
        Mock.Of<ITenantRoleService>(),
        new FakeTimeProvider(Now),
        TestDirectMembership.Build(contexts, new FakeTimeProvider(Now)));

    private static TenantService TenantService(SuppliedContextFactory contexts) => TestTenantService.Build(
        contexts,
        revocation: Revocation(),
        time: new FakeTimeProvider(Now));

    private async Task<(Guid Id, string Token)> InviteByAsync(
        Seeded s, Guid maker, DateTime? expiresAt = null, int? maxUses = null)
    {
        var token = $"token-{Guid.NewGuid():N}";
        var id = await Contexts(s.Tenant).StoreMemberInviteAsync(
            new NewMemberInvite(
                s.Tenant, maker, HashUtils.Sha256Hex(token), [s.CaretakerRole], null, null, false,
                expiresAt ?? Now.UtcDateTime.AddDays(7), maxUses, Now.UtcDateTime, null),
            Ct);
        return (id, token);
    }

    private async Task<MemberInviteRecord> StoredAsync(Seeded s, Guid inviteId) =>
        (await new MemberInviteRepository(Contexts(s.Tenant)).GetForTenantAsync(s.Tenant, Ct)).Single(i => i.Id == inviteId);

    private async Task<List<AuditRow>> RevokedAuditAsync(Seeded s)
    {
        await using var db = Context(Guid.Empty, null);
        return (await db.AuthAuditLog.AsNoTracking()
                .Where(a => a.TenantId == s.Tenant && a.EventType == AuthAuditEventType.MemberInviteRevoked)
                .OrderBy(a => a.Id)
                .ToListAsync())
            .Select(a => new AuditRow(a.EventType, a.TargetSubjectId, a.DetailsJson))
            .ToList();
    }

    private async Task<bool> IsMemberAsync(Seeded s, Guid subject)
    {
        await using var db = Context(Guid.Empty, null);
        return await db.TenantMembers.AnyAsync(m => m.TenantId == s.Tenant && m.SubjectId == subject);
    }

    [Fact]
    public async Task RemovingAMemberRevokesTheLiveInvitesTheyMadeAndAuditsEachOne()
    {
        var s = await SeedAsync("removal");
        var (first, _) = await InviteByAsync(s, s.Maker);
        var (second, _) = await InviteByAsync(s, s.Maker, maxUses: 5);
        var (earlier, _) = await InviteByAsync(s, s.Maker);
        var (expired, _) = await InviteByAsync(s, s.Maker, expiresAt: Now.UtcDateTime.AddDays(-1));
        var (owners, _) = await InviteByAsync(s, s.Owner);
        var revokedBefore = Now.UtcDateTime.AddDays(-2);
        await new MemberInviteRepository(Contexts(s.Tenant)).RevokeAsync(earlier, s.Tenant, revokedBefore, Ct);

        (await TenantService(Contexts(s.Tenant, s.Owner)).RemoveMemberAsync(s.Tenant, s.Maker, allows: null, caller: null)).Ok.Should().BeTrue();

        (await StoredAsync(s, first)).RevokedAt.Should().Be(Now.UtcDateTime);
        (await StoredAsync(s, second)).RevokedAt.Should().Be(Now.UtcDateTime);
        (await StoredAsync(s, earlier)).RevokedAt.Should().Be(revokedBefore, "an invite already revoked keeps its first revocation");
        (await StoredAsync(s, expired)).RevokedAt.Should().BeNull("an invite that cannot be accepted anyway is not rewritten");
        (await StoredAsync(s, owners)).RevokedAt.Should().BeNull("an owner who is still an owner keeps their invites");

        var rows = await RevokedAuditAsync(s);
        rows.Select(r => r.Invite).Should().BeEquivalentTo(
            [earlier.ToString(), first.ToString(), second.ToString()], "each revocation, by a person or by the removal, is one row");
        rows.Should().OnlyContain(r => r.Target == s.Maker);
    }

    [Fact]
    public async Task ARevocationThatMeetsTheRemovalOfTheMakerWaitsForItAndIsNotAuditedAgain()
    {
        var s = await SeedAsync("revoke-during-removal");
        var (invite, _) = await InviteByAsync(s, s.Maker);
        Task<MemberInviteRevocation>? revocation = null;
        var removing = Interrupted(
            s.Tenant,
            BeforeStatement.WriteOf("member_invites"),
            () => revocation = new MemberInviteRepository(Contexts(s.Tenant, s.Owner)).RevokeAsync(invite, s.Tenant, Now.UtcDateTime, Ct),
            s.Owner);

        (await TenantService(removing).RemoveMemberAsync(s.Tenant, s.Maker, allows: null, caller: null)).Ok.Should().BeTrue();

        (await revocation!).Should().Be(MemberInviteRevocation.AlreadyRevoked);
        (await RevokedAuditAsync(s)).Should().ContainSingle();
    }

    [Fact]
    public async Task AnInviteMadeByARemovedMemberIsRefusedForAnyone()
    {
        var s = await SeedAsync("removed-refused");
        var (_, token) = await InviteByAsync(s, s.Maker);
        await TenantService(Contexts(s.Tenant, s.Owner)).RemoveMemberAsync(s.Tenant, s.Maker, allows: null, caller: null);

        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be("revoked");
        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Maker, s.Tenant)).ErrorCode.Should().Be("revoked");

        (await IsMemberAsync(s, s.Joiner)).Should().BeFalse();
        (await IsMemberAsync(s, s.Maker)).Should().BeFalse("a removed member cannot join again through a link they made");
    }

    [Fact]
    public async Task AnInviteWhoseMakerLeftWithoutTheRevocationIsStillRefused()
    {
        var s = await SeedAsync("left-quietly");
        var (id, token) = await InviteByAsync(s, s.Maker);
        var members = new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off);
        var maker = (await members.FindMemberAsync(s.Tenant, s.Maker, Ct))!;
        (await OwnerGuardedWrites.RemoveMemberUnlessLastOwnerAsync(
                Contexts(s.Tenant), AccountLinkRoutes.Off, s.Tenant, maker.Id, MembershipEndHow.Removed, Now.UtcDateTime, Ct))
            .Outcome.Should().Be(OwnerGuardedChange.Changed);
        (await StoredAsync(s, id)).RevokedAt.Should().BeNull();

        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be("revoked");

        (await IsMemberAsync(s, s.Joiner)).Should().BeFalse();
    }

    [Fact]
    public async Task AMakerRemovedAfterTheAcceptReadTheirMembershipStillRefusesTheClaim()
    {
        var s = await SeedAsync("claim-race");
        var (id, token) = await InviteByAsync(s, s.Maker, maxUses: 1);
        var members = new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off);
        var maker = (await members.FindMemberAsync(s.Tenant, s.Maker, Ct))!;
        (await OwnerGuardedWrites.RemoveMemberUnlessLastOwnerAsync(
                Contexts(s.Tenant), AccountLinkRoutes.Off, s.Tenant, maker.Id, MembershipEndHow.Removed, Now.UtcDateTime, Ct))
            .Outcome.Should().Be(OwnerGuardedChange.Changed);

        var service = InviteService(Contexts(s.Tenant), new MakerStillReadsAsMember(Contexts(s.Tenant), s.Maker));

        (await service.AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be("revoked");

        (await IsMemberAsync(s, s.Joiner)).Should().BeFalse();
        (await StoredAsync(s, id)).UseCount.Should().Be(0, "the refused claim gives no use");
    }

    [Fact]
    public async Task AnInviteMadeByAMemberWhoseAccessHasEndedIsRefusedAndListedAsNoLongerValid()
    {
        var s = await SeedAsync("ended", makerAccessEndsAt: Now.UtcDateTime.AddDays(-1));
        var (id, token) = await InviteByAsync(s, s.Maker);
        var service = InviteService(Contexts(s.Tenant));

        (await service.AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be("revoked");
        (await service.AcceptInviteAsync(token, s.Maker, s.Tenant)).ErrorCode.Should().Be("revoked");

        (await IsMemberAsync(s, s.Joiner)).Should().BeFalse();
        (await service.GetInviteByTokenAsync(token, s.Tenant))!.IsValid.Should().BeFalse();
        (await service.GetInvitesForTenantAsync(s.Tenant)).Single(i => i.Id == id).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task AnInviteStopsWorkingAtTheInstantItsMakersAccessEnds()
    {
        var s = await SeedAsync("ends-at", makerAccessEndsAt: Now.UtcDateTime);
        var (_, token) = await InviteByAsync(s, s.Maker);

        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be("revoked");
    }

    [Fact]
    public async Task AnInviteMadeByAMemberWhoseAccessStillRunsIsAccepted()
    {
        var s = await SeedAsync("live-maker", makerAccessEndsAt: Now.UtcDateTime.AddDays(3));
        var (_, token) = await InviteByAsync(s, s.Maker);

        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).Success.Should().BeTrue();

        (await IsMemberAsync(s, s.Joiner)).Should().BeTrue();
    }

    [Fact]
    public async Task AnInviteMadeByAnOwnerIsAccepted()
    {
        var s = await SeedAsync("owner-maker");
        var (_, token) = await InviteByAsync(s, s.Owner);

        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).Success.Should().BeTrue();

        (await IsMemberAsync(s, s.Joiner)).Should().BeTrue();
    }

    [Fact]
    public async Task AnInviteSurvivesTheRemovalOfSomeoneWhoDidNotMakeIt()
    {
        var s = await SeedAsync("bystander");
        var (_, token) = await InviteByAsync(s, s.Owner);
        await TenantService(Contexts(s.Tenant)).AddMemberAsync(s.Tenant, s.Joiner, [s.CaretakerRole], caller: null);
        var bystander = await new SubjectRepository(Contexts(s.Tenant), AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(new NewSubject("bystander-other"), Ct);

        (await TenantService(Contexts(s.Tenant, s.Owner)).RemoveMemberAsync(s.Tenant, s.Joiner, allows: null, caller: null)).Ok.Should().BeTrue();

        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, bystander, s.Tenant)).Success.Should().BeTrue();
        (await RevokedAuditAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task ARemovalRefusedForTheLastOwnerLeavesTheirInvitesLive()
    {
        var s = await SeedAsync("last-owner", makerJoins: false);
        var (id, token) = await InviteByAsync(s, s.Owner);

        (await TenantService(Contexts(s.Tenant, s.Owner)).RemoveMemberAsync(s.Tenant, s.Owner, allows: null, caller: null)).Ok.Should().BeFalse();

        (await StoredAsync(s, id)).RevokedAt.Should().BeNull();
        (await RevokedAuditAsync(s)).Should().BeEmpty();
        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).Success.Should().BeTrue();
    }

    private async Task ChangeMakerAsync(Seeded s, MemberChange change)
    {
        var memberId = (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).FindMemberAsync(s.Tenant, s.Maker, Ct))!.Id;
        (await TenantService(Contexts(s.Tenant, s.Owner)).ChangeMemberAsync(
            s.Tenant, memberId, change, Now.UtcDateTime, allows: null, caller: null, Ct)).Should().Be(OwnerGuardedChange.Changed);
    }

    private static MemberChange ToCaretaker(Seeded s) => new() { AddedRoleIds = [s.CaretakerRole], RemovedRoleIds = [s.AdminRole] };

    [Fact]
    public async Task AnInviteWhoseMakerMayNoLongerGiveItIsRefusedAndListedWithTheReason()
    {
        var s = await SeedAsync("lowered");
        var (id, token) = await InviteByAsync(s, s.Maker);
        await ChangeMakerAsync(s, ToCaretaker(s));
        var service = InviteService(Contexts(s.Tenant));

        (await service.AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be(IMemberInviteService.MakerMayNotGiveCode);

        (await IsMemberAsync(s, s.Joiner)).Should().BeFalse();
        (await service.GetInviteByTokenAsync(token, s.Tenant)).Should().Match<MemberInviteInfo>(i => !i.IsValid && i.MakerMayNotGive && !i.IsRevoked);
        (await service.GetInvitesForTenantAsync(s.Tenant)).Single(i => i.Id == id).Should().Match<MemberInviteInfo>(i => !i.IsValid && i.MakerMayNotGive);
    }

    [Fact]
    public async Task AMakerLoweredWhileTheAcceptWaitedIsReadUnderItsLocks()
    {
        var s = await SeedAsync("lowered-race");
        var (id, token) = await InviteByAsync(s, s.Maker);
        var before = await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off)
            .ReadSubjectMembershipAsync(s.Maker, s.Tenant, Now.UtcDateTime, Ct);
        await ChangeMakerAsync(s, ToCaretaker(s));

        (await InviteService(Contexts(s.Tenant), new MakerReadBefore(Contexts(s.Tenant), before)).AcceptInviteAsync(token, s.Joiner, s.Tenant))
            .ErrorCode.Should().Be(IMemberInviteService.MakerMayNotGiveCode);

        (await StoredAsync(s, id)).UseCount.Should().Be(0);
    }

    private sealed class MakerReadBefore(INocturneDbContextFactory contexts, SubjectMembershipRead? before)
        : TenantMembershipRepository(contexts, AccountLinkRoutes.Off)
    {
        public override Task<SubjectMembershipRead?> ReadSubjectMembershipAsync(
            Guid subjectId, Guid tenantId, DateTime now, CancellationToken ct) => Task.FromResult(before);
    }

    [Fact]
    public async Task AnInviteOfATurnedOffAccountIsRefused()
    {
        var s = await SeedAsync("turned-off");
        var (_, token) = await InviteByAsync(s, s.Maker);
        await using (var db = Context(s.Tenant, null))
            await db.Subjects.Where(x => x.Id == s.Maker).ExecuteUpdateAsync(x => x.SetProperty(y => y.IsActive, false));

        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be(IMemberInviteService.MakerMayNotGiveCode);
    }

    [Fact]
    public async Task AnInviteGivesNoLongerThanItsMakersAccessLastsNow()
    {
        var s = await SeedAsync("shortened");
        var (_, token) = await InviteByAsync(s, s.Maker);
        var end = Now.UtcDateTime.AddDays(2);
        (await EndMakersAccessAsync(Contexts(s.Tenant, s.Owner), s, end)).Should().Be(OwnerGuardedChange.Changed);

        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).Success.Should().BeTrue();

        (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off).FindMemberAsync(s.Tenant, s.Joiner, Ct))!
            .AccessEndsAt.Should().Be(end);
    }

    [Fact]
    public async Task ARemovedMemberCannotUseTheSameInviteAgainAndOthersCan()
    {
        var s = await SeedAsync("removed-again");
        var (_, token) = await InviteByAsync(s, s.Owner);
        var service = InviteService(Contexts(s.Tenant));
        (await service.AcceptInviteAsync(token, s.Joiner, s.Tenant)).Success.Should().BeTrue();
        (await TenantService(Contexts(s.Tenant, s.Owner)).RemoveMemberAsync(s.Tenant, s.Joiner, allows: null, caller: null)).Ok.Should().BeTrue();

        (await service.AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be(IMemberInviteService.RemovedSinceCode);

        (await IsMemberAsync(s, s.Joiner)).Should().BeFalse();
        var invite = (await service.GetInviteByTokenAsync(token, s.Tenant))!;
        (await service.WasRemovedSinceAsync(invite, s.Joiner)).Should().BeTrue();
        (await service.WasRemovedSinceAsync(invite, s.Maker)).Should().BeFalse();
        var other = await new SubjectRepository(Contexts(s.Tenant), AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(new NewSubject("other"), Ct);
        (await service.AcceptInviteAsync(token, other, s.Tenant)).Success.Should().BeTrue();
    }

    [Fact]
    public async Task AMemberWhoLeftMayComeBackWithTheSameInvite()
    {
        var s = await SeedAsync("left-again");
        var (_, token) = await InviteByAsync(s, s.Owner);
        var service = InviteService(Contexts(s.Tenant));
        (await service.AcceptInviteAsync(token, s.Joiner, s.Tenant)).Success.Should().BeTrue();
        (await TenantService(Contexts(s.Tenant, s.Joiner)).RemoveMemberAsync(s.Tenant, s.Joiner, allows: null, caller: null)).Ok.Should().BeTrue();

        (await service.AcceptInviteAsync(token, s.Joiner, s.Tenant)).Success.Should().BeTrue();
    }

    [Fact]
    public async Task ThePendingListNamesWhoMadeEachInvite()
    {
        var s = await SeedAsync("list");
        var (byMaker, _) = await InviteByAsync(s, s.Maker);
        var (byOwner, _) = await InviteByAsync(s, s.Owner);

        var list = await InviteService(Contexts(s.Tenant)).GetInvitesForTenantAsync(s.Tenant);

        list.Single(i => i.Id == byMaker).CreatedByName.Should().Be("list-maker");
        list.Single(i => i.Id == byOwner).CreatedByName.Should().Be("list-owner");
        list.Should().OnlyContain(i => i.IsValid);
    }

    [Fact]
    public async Task ThePendingListMarksOnlyTheInvitesOfMakersNoLongerInForceAsInvalid()
    {
        var s = await SeedAsync("list-mixed", makerAccessEndsAt: Now.UtcDateTime.AddDays(-1));
        var (byEnded, _) = await InviteByAsync(s, s.Maker);
        var (byOwner, _) = await InviteByAsync(s, s.Owner);

        var list = await InviteService(Contexts(s.Tenant)).GetInvitesForTenantAsync(s.Tenant);

        list.Single(i => i.Id == byEnded).Should().Match<MemberInviteInfo>(i => !i.IsValid && i.IsRevoked);
        list.Single(i => i.Id == byOwner).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task ARemovedMemberCannotMakeAnInviteAndTheirRejoiningRevivesNone()
    {
        var s = await SeedAsync("create-removed");
        (await RemoveMakerAsync(s)).Ok.Should().BeTrue();
        var token = NewToken();

        ShouldBeRefused(await CreateAsync(NewInvite(s, s.Maker, token)), MemberInviteCreationRefusal.MakerNotInForce);

        await RejoinAsync(s);
        (await StoredInvitesAsync(s)).Should().BeEmpty();
        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be("invalid_token");
    }

    [Fact]
    public async Task AMemberWhoseAccessHasEndedCannotMakeAnInvite()
    {
        var s = await SeedAsync("create-ended", makerAccessEndsAt: Now.UtcDateTime);

        ShouldBeRefused(await CreateAsync(NewInvite(s, s.Maker, NewToken())), MemberInviteCreationRefusal.MakerNotInForce);

        (await StoredInvitesAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task ACreationThatWaitsForARemovalIsRefusedAndTheirRejoiningRevivesNothing()
    {
        var s = await SeedAsync("removal-first");
        var token = NewToken();
        Task<MemberInviteCreation>? creation = null;
        var removing = Interrupted(
            s.Tenant, BeforeStatement.WriteOf("tenant_members"), () => creation = CreateAsync(NewInvite(s, s.Maker, token)), s.Owner);

        (await TenantService(removing).RemoveMemberAsync(s.Tenant, s.Maker, allows: null, caller: null, Ct)).Ok.Should().BeTrue();

        ShouldBeRefused(await creation!.WaitAsync(Eventually.DefaultPatience), MemberInviteCreationRefusal.MakerNotInForce);
        await RejoinAsync(s);
        (await StoredInvitesAsync(s)).Should().BeEmpty();
        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be("invalid_token");
    }

    [Fact]
    public async Task ARemovalThatWaitsForACreationRevokesTheInviteAndTheirRejoiningRevivesNothing()
    {
        var s = await SeedAsync("creation-first");
        var token = NewToken();
        Task<MemberRemovalResult>? removal = null;
        var creating = new MemberInviteRepository(Interrupted(s.Tenant, InviteInsert, () => removal = RemoveMakerAsync(s)));

        var created = await creating.CreateAsync(NewInvite(s, s.Maker, token), maker: null, Ct);

        (await removal!.WaitAsync(Eventually.DefaultPatience)).Ok.Should().BeTrue();
        created.Refusal.Should().BeNull();
        (await StoredAsync(s, created.Id!.Value)).RevokedAt.Should().Be(Now.UtcDateTime);
        (await RevokedAuditAsync(s)).Should().ContainSingle().Which.Invite.Should().Be(created.Id.ToString());
        await RejoinAsync(s);
        (await InviteService(Contexts(s.Tenant)).AcceptInviteAsync(token, s.Joiner, s.Tenant)).ErrorCode.Should().Be("revoked");
    }

    [Fact]
    public async Task ACreationThatWaitsForALoweredEndGivesAccessNoLongerThanThatEnd()
    {
        var s = await SeedAsync("lowered-first");
        var end = Now.UtcDateTime.AddDays(2);
        Task<MemberInviteCreation>? creation = null;
        var lowering = Interrupted(
            s.Tenant, BeforeStatement.WriteOf("tenant_members"), () => creation = CreateAsync(NewInvite(s, s.Maker, NewToken())), s.Owner);

        (await EndMakersAccessAsync(lowering, s, end)).Should().Be(OwnerGuardedChange.Changed);

        var created = await creation!.WaitAsync(Eventually.DefaultPatience);
        (await StoredAsync(s, created.Id!.Value)).AccessEndsAt.Should().Be(end);
    }

    [Fact]
    public async Task AnInviteKeepsAnEndSoonerThanItsMakersOwn()
    {
        var s = await SeedAsync("sooner", makerAccessEndsAt: Now.UtcDateTime.AddDays(3));
        var sooner = Now.UtcDateTime.AddDays(1);

        var created = await CreateAsync(NewInvite(s, s.Maker, NewToken(), accessEndsAt: sooner));

        (await StoredAsync(s, created.Id!.Value)).AccessEndsAt.Should().Be(sooner);
    }

    [Fact]
    public async Task AnOwnerInviteWhoseMakerNowHasAnEndIsNotStoredAndOneWhoseMakerHasNoneNeverEnds()
    {
        var s = await SeedAsync("owner-role", makerAccessEndsAt: Now.UtcDateTime.AddDays(3));
        var owner = (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off)
            .FindRoleIdBySlugAsync(s.Tenant, RoleSeeds.Owner, Ct))!.Value;

        ShouldBeRefused(await CreateAsync(NewInvite(s, s.Maker, NewToken(), owner)), MemberInviteCreationRefusal.OwnerAccessEnds);
        (await StoredInvitesAsync(s)).Should().BeEmpty();

        var created = await CreateAsync(NewInvite(s, s.Owner, NewToken(), owner));
        (await StoredAsync(s, created.Id!.Value)).AccessEndsAt.Should().BeNull();
    }

    /// <summary>Reads the maker as a member, as an accept that checked them before their removal committed does.</summary>
    private sealed class MakerStillReadsAsMember(INocturneDbContextFactory contexts, Guid maker)
        : TenantMembershipRepository(contexts, AccountLinkRoutes.Off)
    {
        public override Task<bool> IsMemberAsync(Guid tenantId, Guid subjectId, DateTime now, CancellationToken ct) =>
            subjectId == maker ? Task.FromResult(true) : base.IsMemberAsync(tenantId, subjectId, now, ct);
    }
}
