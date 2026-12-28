using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// The pause of a member on PostgreSQL under the runtime role: every read that gives access finds no membership while
/// it stands, nothing they hold or made is changed by it, nothing but a resume lifts it, and who may set it.
/// </summary>
[Trait("Category", "Integration")]
public class MemberPausePostgresTests(MemberPausePostgresTests.Database database) : IClassFixture<MemberPausePostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly FakeTimeProvider _clock = new(Now);

    public sealed class Database() : MigratedDatabase("member_pause");

    private sealed record Site(Guid Tenant, Guid Owner, Guid Manager, Guid Sam, Guid OwnerRole, Guid Viewer);

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    private SuppliedContextFactory Contexts(Guid tenant, Guid? actor = null) => new(() =>
    {
        var context = TestContexts.Context(database.AppConnectionString)
            .ActingAs(actor is { } subject ? new TestAuditActor { SubjectId = subject } : null);
        context.TenantId = tenant;
        return context;
    });

    private TenantMembershipRepository Members(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off);

    private SubjectRepository Subjects(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off, time: _clock);

    private OAuthGrantRepository Grants(Guid tenant) => new(Contexts(tenant));

    private TenantService Tenants(Site s, Guid? actor = null, GuestSessionCacheService? sessions = null) => TestTenantService.Build(
        Contexts(s.Tenant, actor), time: _clock,
        revocation: sessions is null ? null : new GrantRevocationService(sessions, new MemoryCache(new MemoryCacheOptions())));

    private async Task<Site> SeedAsync(string slug, DateTime? samEnds = null, DateTime? managerEnds = null)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"{slug}-{tenant:N}", "member-pause");
        var members = Members(tenant);
        await members.SeedRolesAsync(tenant, Ct);
        async Task<Guid> RoleAsync(string role) => (await members.FindRoleIdBySlugAsync(tenant, role, Ct))!.Value;
        async Task<Guid> JoinAsync(string name, Guid role, DateTime? ends = null, bool limited = false)
        {
            var subject = await Subjects(tenant).CreateAsync(new NewSubject($"{slug}-{name}-{tenant:N}"), Ct);
            (await members.AddMemberAsync(
                new NewTenantMember(tenant, subject, [role], [Scope.AlertsRead], Username: name, LimitTo24Hours: limited, AccessEndsAt: ends)
                { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();
            return subject;
        }

        var (owner, viewer) = (await RoleAsync(RoleSeeds.Owner), await RoleAsync(RoleSeeds.Viewer));
        return new Site(
            tenant, await JoinAsync("owner", owner), await JoinAsync("manager", await RoleAsync(RoleSeeds.Admin), managerEnds),
            await JoinAsync("sam", viewer, samEnds, limited: true), owner, viewer);
    }

    private async Task<TenantMemberRecord> MemberAsync(Site s, Guid subject) => (await Members(s.Tenant).FindMemberAsync(s.Tenant, subject, Ct))!;

    private async Task<MemberPauseOutcome> SetAsync(Site s, bool paused, Guid? by = null, GuestSessionCacheService? sessions = null)
    {
        var caller = by ?? s.Owner;
        return await Tenants(s, caller, sessions).SetMemberPausedAsync(
            s.Tenant, (await MemberAsync(s, s.Sam)).Id, paused, allows: null, new CallerStanding(caller, _clock, _ => true), Ct);
    }

    private Task PauseAsync(Site s) => SetAsync(s, paused: true);

    private Task<bool> HasAccessAsync(Site s) => Members(s.Tenant).IsMemberAsync(s.Tenant, s.Sam, UtcNow, Ct);

    private async Task<List<MemberHistoryEntry>> HistoryAsync(Site s) =>
        [.. (await new MemberHistoryReader(Contexts(s.Tenant)).GetAsync(s.Tenant, s.Sam, 50, 0, UtcNow, Ct)).Data
            .Where(e => e.Kind is MemberHistoryKind.Paused or MemberHistoryKind.Resumed)];

    /// <summary>Whether each read that gives a person access finds one for Sam, by what it serves.</summary>
    private async Task<Dictionary<string, bool>> AccessReadsAsync(Site s, string keyHash, string secretHash)
    {
        var (tenant, sam, now) = (s.Tenant, s.Sam, UtcNow);
        var members = Members(tenant);
        var service = new TenantMemberService(members, _clock);
        async Task<bool> GrantHasMembershipAsync(DirectGrantLookup lookup) =>
            (await Grants(tenant).FindLiveDirectGrantAsync(tenant, lookup, now, Ct))!.Membership is not null;

        return new Dictionary<string, bool>
        {
            ["session or app token"] = (await members.ReadSubjectMembershipAsync(sam, tenant, now, Ct))!.Membership is not null,
            ["API key"] = await GrantHasMembershipAsync(new DirectGrantLookup.ByTokenHash([keyHash])),
            ["legacy secret"] = await GrantHasMembershipAsync(new DirectGrantLookup.ByLegacySecretHash(secretHash)),
            ["live connection"] = await members.GetMemberAccessAsync(tenant, sam, now, Ct) is not null,
            ["sign-in and chat"] = await members.IsMemberAsync(tenant, sam, now, Ct),
            ["sign-in by username"] = await Subjects(tenant).FindMemberByUsernameAsync(tenant, await UsernameAsync(s), false, now, Ct) is not null,
            ["session roles"] = (await members.GetMemberRoleNamesAsync(tenant, sam, now, Ct)).Count > 0,
            ["overview"] = (await members.ListMembershipsOfSubjectAsync(sam, now, Ct)).Count > 0,
            ["site list"] = (await members.ListTenantsOfSubjectAsync(sam, true, now, Ct)).Count > 0,
            ["site sources"] = (await members.ListSourcesOfSubjectAsync(sam, now, Ct)).Count > 0,
            ["alerts"] = (await members.ListLivePeopleAsync(tenant, now, Ct)).Where(InAppRecipients.MayReceive).Any(m => m.SubjectId == sam),
            ["clock face"] = (await ClockFaceOwnerScopes.ResolveAsync(service, tenant, new ClockFace { UserId = sam.ToString() }, Ct)).Scopes.Count > 0,
        };
    }

    private async Task<string> UsernameAsync(Site s) => (await Subjects(s.Tenant).GetAsync(s.Sam, Ct))!.Username!;

    private Task<Guid> KeyAsync(Site s, string? tokenHash, string? secretHash) => Grants(s.Tenant).CreateAsync(
        new NewOAuthGrant(null, s.Sam, OAuthGrantTypes.Direct, [Scope.GlucoseRead], "key", tokenHash, secretHash, null, false), Ct);

    private Task<Guid> GuestLinkAsync(Site s, Guid maker, string codeHash) => Grants(s.Tenant).CreateAsync(
        new NewOAuthGrant(
            null, s.Owner, OAuthGrantTypes.Guest, [Scope.GlucoseRead], "nurse", codeHash, null, UtcNow.AddDays(2), false,
            CreatedBySubjectId: maker),
        Ct);

    [Fact]
    public async Task Every_access_read_finds_no_membership_while_paused_and_the_same_one_after_the_resume()
    {
        var s = await SeedAsync("reads", samEnds: Now.UtcDateTime.AddDays(30));
        await using (var admin = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString))
            await admin.ExecuteAsync($"UPDATE subjects SET username = 'sam-{s.Sam:N}' WHERE id = '{s.Sam}'");
        var (key, secret) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        await KeyAsync(s, key, null);
        await KeyAsync(s, null, secret);
        var before = await MemberAsync(s, s.Sam);
        (await AccessReadsAsync(s, key, secret)).Where(r => !r.Value).Should().BeEmpty("each read finds a member who is not paused");

        (await SetAsync(s, paused: true)).Should().Be(MemberPauseOutcome.Done);

        (await AccessReadsAsync(s, key, secret)).Where(r => r.Value).Should().BeEmpty();
        (await MemberAsync(s, s.Sam)).Should().BeEquivalentTo(before, o => o.Excluding(m => m.Pause), "a pause changes nothing they hold");
        (await MemberAsync(s, s.Sam)).Pause.Should().Be(new MembershipPause(Now.UtcDateTime, s.Owner));

        (await SetAsync(s, paused: false)).Should().Be(MemberPauseOutcome.Done);

        (await AccessReadsAsync(s, key, secret)).Where(r => !r.Value).Should().BeEmpty();
        (await MemberAsync(s, s.Sam)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_pause_leaves_the_other_sites_of_the_person_alone()
    {
        var s = await SeedAsync("here");
        var other = await SeedAsync("there");
        (await Members(other.Tenant).AddMemberAsync(
            new NewTenantMember(other.Tenant, s.Sam, [other.Viewer]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();

        await PauseAsync(s);

        (await Members(other.Tenant).ListMembershipsOfSubjectAsync(s.Sam, UtcNow, Ct)).Select(m => m.Tenant.Id).Should().Equal(other.Tenant);
    }

    [Fact]
    public async Task Pausing_and_resuming_twice_changes_nothing_the_second_time_and_the_history_names_who_did_each()
    {
        var s = await SeedAsync("twice");

        (await SetAsync(s, paused: false)).Should().Be(MemberPauseOutcome.Done);
        (await HistoryAsync(s)).Should().BeEmpty("a member who is not paused has nothing to resume");

        await PauseAsync(s);
        _clock.Advance(TimeSpan.FromHours(1));
        (await SetAsync(s, paused: true, by: s.Manager)).Should().Be(MemberPauseOutcome.Done);
        (await MemberAsync(s, s.Sam)).Pause.Should().Be(new MembershipPause(Now.UtcDateTime, s.Owner), "the first pause stands");
        (await SetAsync(s, paused: false, by: s.Manager)).Should().Be(MemberPauseOutcome.Done);
        (await SetAsync(s, paused: false)).Should().Be(MemberPauseOutcome.Done);

        (await HistoryAsync(s)).Select(e => (e.Kind, e.Actor.SubjectId, e.Member!.SubjectId)).Should().Equal(
            (MemberHistoryKind.Resumed, s.Manager, s.Sam), (MemberHistoryKind.Paused, s.Owner, s.Sam));
    }

    [Fact]
    public async Task No_change_of_what_they_hold_lifts_a_pause_and_the_resume_gives_the_changed_access()
    {
        var s = await SeedAsync("edits");
        await PauseAsync(s);
        var member = await MemberAsync(s, s.Sam);
        var caretaker = (await Members(s.Tenant).FindRoleIdBySlugAsync(s.Tenant, RoleSeeds.Caretaker, Ct))!.Value;
        var end = Now.UtcDateTime.AddDays(3);

        (await Tenants(s).ChangeMemberAsync(
            s.Tenant, member.Id,
            new MemberChange
            {
                RemovedRoleIds = [s.Viewer],
                AddedRoleIds = [caretaker],
                DirectPermissions = new MemberPermissionsChange([Scope.AlertsRead], []),
                LimitTo24Hours = false,
                AccessEnd = new MemberAccessEnd(end),
            },
            at: null, allows: null, caller: null, Ct)).Should().Be(OwnerGuardedChange.Changed);

        (await HasAccessAsync(s)).Should().BeFalse();
        await SetAsync(s, paused: false);
        var access = (await Members(s.Tenant).GetMemberAccessAsync(s.Tenant, s.Sam, UtcNow, Ct))!;
        access.LimitTo24Hours.Should().BeFalse();
        access.AccessEndsAt.Should().Be(end);
        access.EffectivePermissions.Should().BeEquivalentTo(RoleSeeds.Permissions[RoleSeeds.Caretaker]);
    }

    [Fact]
    public async Task An_end_date_that_passes_during_a_pause_still_ends_the_access()
    {
        var s = await SeedAsync("ends", samEnds: Now.UtcDateTime.AddDays(1));
        await PauseAsync(s);
        _clock.Advance(TimeSpan.FromDays(2));

        (await SetAsync(s, paused: false)).Should().Be(MemberPauseOutcome.Done);

        (await HasAccessAsync(s)).Should().BeFalse();
    }

    [Fact]
    public async Task A_paused_member_is_already_a_member_and_one_whose_ended_access_is_replaced_stays_paused()
    {
        var s = await SeedAsync("rejoin", samEnds: Now.UtcDateTime.AddDays(1));
        await PauseAsync(s);
        Task<bool> AddAgainAsync() => Tenants(s).AddMemberAsync(s.Tenant, s.Sam, [s.Viewer], caller: null, ct: Ct);

        (await Members(s.Tenant).IsDirectMemberAsync(s.Tenant, s.Sam, UtcNow, Ct)).Should().BeTrue();
        (await AddAgainAsync()).Should().BeFalse();

        _clock.Advance(TimeSpan.FromDays(2));
        (await AddAgainAsync()).Should().BeTrue();

        var again = await MemberAsync(s, s.Sam);
        again.AccessEndsAt.Should().BeNull();
        again.Pause.Should().Be(new MembershipPause(Now.UtcDateTime, s.Owner));
        (await HasAccessAsync(s)).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_a_paused_member_removes_the_pause()
    {
        var s = await SeedAsync("removed");
        await PauseAsync(s);

        (await Tenants(s).RemoveMemberAsync(s.Tenant, s.Sam, allows: null, caller: null, Ct)).Ok.Should().BeTrue();
        (await Tenants(s).AddMemberAsync(s.Tenant, s.Sam, [s.Viewer], caller: null, ct: Ct)).Should().BeTrue();

        (await HasAccessAsync(s)).Should().BeTrue();
    }

    [Fact]
    public async Task A_paused_member_cannot_become_an_owner_by_a_change_or_by_joining_again()
    {
        var s = await SeedAsync("owner-role", samEnds: Now.UtcDateTime.AddDays(1));
        await PauseAsync(s);
        var give = new MemberChange { AddedRoleIds = [s.OwnerRole], AccessEnd = new MemberAccessEnd(null) };
        var member = (await MemberAsync(s, s.Sam)).Id;

        await FluentActions.Awaiting(() => Tenants(s).ChangeMemberAsync(s.Tenant, member, give, null, null, null, Ct))
            .Should().ThrowAsync<PausedOwnerException>();
        _clock.Advance(TimeSpan.FromDays(2));
        await FluentActions.Awaiting(() => Tenants(s).AddMemberAsync(s.Tenant, s.Sam, [s.OwnerRole], caller: null, ct: Ct))
            .Should().ThrowAsync<PausedOwnerException>();

        var left = await MemberAsync(s, s.Sam);
        left.IsOwner.Should().BeFalse();
        left.Pause.Should().NotBeNull();
        left.AccessEndsAt.Should().NotBeNull("the refused change leaves the end date too");
    }

    [Fact]
    public async Task An_owner_and_a_system_subject_are_never_paused()
    {
        var s = await SeedAsync("never");
        var device = await Subjects(s.Tenant).EnsureDeviceSubjectAsync(Ct);
        async Task<MemberPauseOutcome> PauseSubjectAsync(Guid subject) => await Tenants(s).SetMemberPausedAsync(
            s.Tenant, (await MemberAsync(s, subject)).Id, paused: true, allows: null, caller: null, Ct);

        (await PauseSubjectAsync(s.Owner)).Should().Be(MemberPauseOutcome.Owner);
        (await PauseSubjectAsync(device)).Should().Be(MemberPauseOutcome.SystemSubject);
        (await MemberAsync(s, s.Owner)).Pause.Should().BeNull();
        (await MemberAsync(s, device)).Pause.Should().BeNull();
        (await Tenants(s).SetMemberPausedAsync(s.Tenant, Guid.NewGuid(), true, null, null, Ct)).Should().Be(MemberPauseOutcome.NotFound);
    }

    [Fact]
    public async Task The_guest_links_a_paused_member_made_open_nothing_and_one_by_somebody_else_goes_on()
    {
        var s = await SeedAsync("guests");
        var sessions = new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions()));
        var (theirs, others) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        var open = await GuestLinkAsync(s, s.Sam, Guid.NewGuid().ToString("N"));
        await GuestLinkAsync(s, s.Sam, theirs);
        await GuestLinkAsync(s, s.Owner, others);
        await using (var admin = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString))
            await admin.ExecuteAsync($"UPDATE oauth_grants SET activated_at = now() WHERE id = '{open}'");
        var presentation = new GrantPresentation(null, null);
        sessions.Set(s.Tenant, open, new GuestSessionInfo(open, s.Tenant, s.Owner, [Scope.GlucoseRead], null, UtcNow.AddDays(1)));

        await SetAsync(s, paused: true, sessions: sessions);

        sessions.TryGet(s.Tenant, open, out _).Should().BeFalse("the open session stops at once on this instance");
        (await Grants(s.Tenant).IsMadeByPausedMemberAsync(open, Ct)).Should().BeTrue();
        (await Grants(s.Tenant).ActivateGuestAsync(theirs, UtcNow, presentation, Ct)).Should().BeNull();
        (await Grants(s.Tenant).IsGuestCodePausedAsync(theirs, UtcNow, Ct)).Should().BeTrue();
        (await Grants(s.Tenant).IsGuestCodePausedAsync(others, UtcNow, Ct)).Should().BeFalse();
        (await Grants(s.Tenant).HasRedeemableGuestCodeAsync(UtcNow, Ct)).Should().BeTrue("the owner's code still waits");
        (await Grants(s.Tenant).ActivateGuestAsync(others, UtcNow, presentation, Ct)).Should().NotBeNull();
        (await Grants(s.Tenant).HasRedeemableGuestCodeAsync(UtcNow, Ct)).Should().BeFalse();

        sessions.Set(s.Tenant, open, null);
        await SetAsync(s, paused: false, sessions: sessions);

        sessions.TryGet(s.Tenant, open, out _).Should().BeFalse("a cached refusal does not outlast the resume");
        (await Grants(s.Tenant).IsMadeByPausedMemberAsync(open, Ct)).Should().BeFalse();
        (await Grants(s.Tenant).ActivateGuestAsync(theirs, UtcNow, presentation, Ct)).Should().NotBeNull("the pause spent no code");
    }

    /// <summary>
    /// A link shows only what its maker may give now, and a paused maker may give nothing. The guest must still be told
    /// apart from one whose maker is gone, who loses the cookie.
    /// </summary>
    [Fact]
    public async Task An_open_guest_link_of_a_paused_maker_reads_paused_and_one_of_a_removed_maker_reads_gone()
    {
        var s = await SeedAsync("reading");
        var (redeemed, unused) = ("ABCDEFG", "HJKMNPQ");
        var open = await GuestLinkAsync(s, s.Sam, CredentialHash.GuestCode(redeemed));
        await GuestLinkAsync(s, s.Sam, CredentialHash.GuestCode(unused));
        var sessions = new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions()));
        var links = new GuestLinkService(
            Contexts(s.Tenant), Grants(s.Tenant), Members(s.Tenant), sessions,
            new GrantRevocationService(sessions, new MemoryCache(new MemoryCacheOptions())), _clock, NullLogger<GuestLinkService>.Instance);
        (await links.ActivateAsync(redeemed, null, null, Ct)).Success.Should().BeTrue();
        (await links.ReadSessionAsync(open, Ct)).Session!.LimitTo24Hours.Should().BeTrue("the maker sees no more themselves");

        await PauseAsync(s);

        (await links.ReadSessionAsync(open, Ct)).Should().Be(new GuestSessionReading(null, Paused: true));
        (await links.ActivateAsync(unused, null, null, Ct)).Error.Should().Be("This guest link does not work now. Try again later.");

        await SetAsync(s, paused: false);

        (await links.ReadSessionAsync(open, Ct)).Session.Should().NotBeNull();
        (await links.ActivateAsync(unused, null, null, Ct)).Success.Should().BeTrue("the pause spent no code");

        await using (var admin = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString))
            await admin.ExecuteAsync($"DELETE FROM tenant_members WHERE subject_id = '{s.Sam}'");

        (await links.ReadSessionAsync(open, Ct)).Should().Be(new GuestSessionReading(null, Paused: false));
    }

    [Fact]
    public async Task A_person_paused_while_they_wait_makes_and_keeps_no_credential_and_their_invites_stop()
    {
        var s = await SeedAsync("maker");
        var maker = new CredentialMaker(s.Sam, null, ReadAsMember: true);
        async Task InUnitAsync(Func<DbUnitOfWork, Task> work)
        {
            await using var unit = await DbUnitOfWork.OpenForTenantAsync(Contexts(s.Tenant), s.Tenant, Ct);
            await unit.CommitAsync(async _ => { await work(unit); return true; }, ct: Ct);
        }

        Task MakeAsync() => InUnitAsync(unit => MemberCreations.LockMakerAsync(unit, maker, Ct));
        Task KeepAsync() => InUnitAsync(unit => MemberCreations.LockKeeperAsync(unit, s.Sam, readAsMember: true, UtcNow, Ct));
        var invites = new MemberInviteRepository(Contexts(s.Tenant));
        await Contexts(s.Tenant).StoreMemberInviteAsync(
            new NewMemberInvite(s.Tenant, s.Sam, Guid.NewGuid().ToString("N"), [s.Viewer], null, "Family", false, UtcNow.AddDays(7), null, UtcNow, null), Ct);
        var run = Guid.CreateVersion7();
        await using (var db = await Contexts(s.Tenant).CreateForTenantAsync(s.Tenant, Ct))
        {
            var source = new MigrationSourceEntity { Id = Guid.CreateVersion7(), TenantId = s.Tenant, SourceIdentifier = $"{run}", CreatedAt = UtcNow };
            db.MigrationSources.Add(source);
            db.MigrationRuns.Add(new MigrationRunEntity
            {
                Id = run,
                SourceId = source.Id,
                TenantId = s.Tenant,
                CreatedAt = UtcNow,
                StartedAt = UtcNow,
                StartedBySubjectId = s.Sam,
                StarterReadAsMember = true,
            });
            await db.SaveChangesAsync(Ct);
        }

        await MakeAsync();
        await KeepAsync();
        (await invites.GetMakersInForceAsync(s.Tenant, UtcNow, Ct)).Should().Contain(s.Sam);

        await PauseAsync(s);

        await FluentActions.Awaiting(MakeAsync).Should().ThrowAsync<MemberAccessChangedException>();
        await FluentActions.Awaiting(KeepAsync).Should().ThrowAsync<MemberAccessChangedException>();
        (await invites.GetMakersInForceAsync(s.Tenant, UtcNow, Ct)).Should().NotContain(s.Sam);
        await FluentActions.Awaiting(() => Grants(s.Tenant).AdoptMadeCredentialAsync(
                new AdoptedLegacyCredential(s.Sam, "Nightscout", [Scope.GlucoseRead], LegacySecretHash: Guid.NewGuid().ToString("N")), maker, Ct))
            .Should().ThrowAsync<MemberAccessChangedException>();
        await InUnitAsync(async unit =>
            (await MemberCreations.LockImportStarterAsync(unit, run, Ct))!.SubjectId.Should().Be(s.Sam, "an import belongs to the site"));
    }

    private async Task<MemberInviteController> ActionsAsync(Site s, Guid caller)
    {
        var (read, _) = await RequestMembership.ReadAsync(Members(s.Tenant), caller, s.Tenant, UtcNow, Ct);
        var http = MemberRequests.Start(
            TestRequestServices.Build(clamped: false, also: services => services.AddSingleton<TimeProvider>(_clock).AddActiveSubjects()), read);
        return new MemberInviteController(
            Mock.Of<IMemberInviteService>(), Tenants(s, caller), Mock.Of<ITenantRoleService>(), Mock.Of<ITenantMemberService>(),
            SettableTenantAccessor.Resolved(s.Tenant), Members(s.Tenant))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    [Fact]
    public async Task A_manager_pauses_and_resumes_a_member_with_no_body_and_the_member_list_says_since_when()
    {
        var s = await SeedAsync("list");
        var sam = (await MemberAsync(s, s.Sam)).Id;
        var actions = await ActionsAsync(s, s.Manager);
        async Task<DateTime?> ListedAsync() => ((await actions.GetMembers(Ct)).Should().BeOfType<OkObjectResult>().Subject.Value
            as List<TenantMemberDto>)!.Single(m => m.SubjectId == s.Sam).PausedAt;

        for (var call = 0; call < 2; call++)
        {
            (await actions.PauseMember(sam, Ct)).Should().BeOfType<NoContentResult>();
            (await ListedAsync()).Should().Be(Now.UtcDateTime);
        }

        for (var call = 0; call < 2; call++)
        {
            (await actions.ResumeMember(sam, Ct)).Should().BeOfType<NoContentResult>();
            (await ListedAsync()).Should().BeNull();
        }

        (await actions.PauseMember(Guid.NewGuid(), Ct)).Should().BeOfType<NotFoundResult>();
    }

    public enum Refused
    {
        Owner,
        Yourself,
        Above,
        Outlasts,
        System,
    }

    [Theory]
    [InlineData(Refused.Owner, StatusCodes.Status400BadRequest, "An owner's access cannot be paused.")]
    [InlineData(Refused.Yourself, StatusCodes.Status400BadRequest, "Cannot pause or resume your own access; ask another member with members.manage.")]
    [InlineData(Refused.Above, StatusCodes.Status403Forbidden, HttpContextExtensions.MemberHoldsMoreDetail)]
    [InlineData(Refused.Outlasts, StatusCodes.Status403Forbidden, HttpContextExtensions.MemberOutlastsCallerDetail)]
    [InlineData(Refused.System, StatusCodes.Status400BadRequest, "The access of a system member cannot be paused.")]
    public async Task A_manager_is_refused(Refused refused, int status, string detail)
    {
        var s = await SeedAsync($"refused-{refused}", managerEnds: refused == Refused.Outlasts ? Now.UtcDateTime.AddDays(2) : null);
        if (refused == Refused.Above)
        {
            // The admin role holds neither of the platform's own permissions, so full access is above it.
            await Members(s.Tenant).SetDirectPermissionsAsync(s.Tenant, (await MemberAsync(s, s.Sam)).Id, [Scope.FullAccess], UtcNow, Ct);
        }

        var target = refused switch
        {
            Refused.Owner => s.Owner,
            Refused.Yourself => s.Manager,
            Refused.System => await Subjects(s.Tenant).EnsureDeviceSubjectAsync(Ct),
            _ => s.Sam,
        };
        var id = (await MemberAsync(s, target)).Id;
        var actions = await ActionsAsync(s, s.Manager);

        ShouldRefuse(await actions.PauseMember(id, Ct));
        (await MemberAsync(s, target)).Pause.Should().BeNull();

        if (refused is Refused.Above or Refused.Outlasts)
        {
            await PauseAsync(s);
            ShouldRefuse(await actions.ResumeMember(id, Ct));
            (await MemberAsync(s, target)).Pause.Should().NotBeNull("a manager who may not pause them may not resume them either");
        }

        void ShouldRefuse(IActionResult result)
        {
            var problem = result.Should().BeAssignableTo<ObjectResult>().Subject;
            problem.Value.Should().BeAssignableTo<ProblemDetails>().Which.Detail.Should().Be(detail);
            problem.StatusCode.Should().Be(status);
        }
    }
}
