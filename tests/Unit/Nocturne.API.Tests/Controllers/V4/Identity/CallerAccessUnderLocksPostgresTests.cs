using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Identity;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// A change to a member, a role, a request or an invite is judged on what its caller holds under the locks of the
/// change, on PostgreSQL under the runtime role: each test starts the caller's request first, changes the caller while
/// the request waits, and then lets it run. Two people who change each other at once are decided one after the other.
/// </summary>
[Trait("Category", "Integration")]
public class CallerAccessUnderLocksPostgresTests(CallerAccessUnderLocksPostgresTests.Database database)
    : IClassFixture<CallerAccessUnderLocksPostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>What a caller who still runs the members and roles keeps, without treatments or the site settings.</summary>
    private static readonly string[] KeptByManager =
        [Scope.MembersManage, Scope.MembersInvite, Scope.RolesManage, Scope.GlucoseRead];

    private readonly FakeTimeProvider _clock = new(Now);

    public sealed class Database() : MigratedDatabase("caller_under_locks");

    public enum Act
    {
        ChangePermissions,
        Remove,
        EditRole,
        DeleteRole,
        ApproveRequest,
        Invite,
        StepDown,
        Pause,
        Resume,
    }

    private sealed record Site(
        Guid Tenant, Guid Owner, Guid Caller, Guid Peer, Guid Target, Guid Requester, Guid Request, Guid Night,
        Guid OwnerRole, Guid Admin, Guid Caretaker, Guid Viewer);

    private SuppliedContextFactory Contexts(Guid tenant, StatementRecorder? recorder = null) =>
        new(() => TestContexts.Context(database.AppConnectionString, tenant, recorder is null ? null : [recorder]));

    private TenantMembershipRepository Members(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off);

    private SubjectRepository Subjects(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off, time: TimeProvider.System);

    private TenantService Tenants(Site s, StatementRecorder? recorder = null) =>
        TestTenantService.Build(Contexts(s.Tenant, recorder), time: _clock);

    private TenantRoleService Roles(Site s)
    {
        var contexts = Contexts(s.Tenant);
        return new TenantRoleService(
            Members(s.Tenant), _clock, new MemberInviteRepository(contexts), new TeamRepository(contexts), contexts,
            new GrantRevocationService(
                new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())));
    }

    private async Task<Site> SeedAsync(
        string slug, string callerRole = RoleSeeds.Admin, IReadOnlyList<string>? callerCustomRole = null, DateTime? callerEnds = null)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"{slug}-{tenant:N}", "caller-under-locks");
        var members = Members(tenant);
        await members.SeedRolesAsync(tenant, Ct);
        async Task<Guid> RoleAsync(string role) => (await members.FindRoleIdBySlugAsync(tenant, role, Ct))!.Value;
        Task<Guid> SubjectAsync(string name) => Subjects(tenant).CreateAsync(new NewSubject($"{slug}-{name}"), Ct);

        var requester = await SubjectAsync("requester");
        var site = new Site(
            tenant, await SubjectAsync("owner"), await SubjectAsync("caller"), await SubjectAsync("peer"),
            await SubjectAsync("target"), requester,
            await members.CreateRequestAsync(new NewMembershipRequest(tenant, requester, null, Now.UtcDateTime), Ct),
            (await members.CreateRoleAsync(new NewTenantRole(tenant, "Night", "night", null, [Scope.GlucoseRead], IsSystem: false), Ct)).Id,
            await RoleAsync(RoleSeeds.Owner), await RoleAsync(RoleSeeds.Admin), await RoleAsync(RoleSeeds.Caretaker),
            await RoleAsync(RoleSeeds.Viewer));

        // A site keeps an owner who can sign in, so the other owner needs a passkey for the caller to be lowered from one.
        await new PasskeyCredentialRepository(Contexts(tenant)).CreateAsync(
            new NewPasskeyCredential(site.Owner, site.Owner.ToByteArray(), [1], 0, [], null, null, Now.UtcDateTime), Ct);

        var held = callerCustomRole is null
            ? await RoleAsync(callerRole)
            : (await members.CreateRoleAsync(new NewTenantRole(tenant, "Helpers", "helpers", null, callerCustomRole, IsSystem: false), Ct)).Id;
        await JoinAsync(site.Owner, [site.OwnerRole]);
        await JoinAsync(site.Caller, [held], ends: callerEnds);
        await JoinAsync(site.Peer, [site.Admin]);
        await JoinAsync(site.Target, [], [Scope.GlucoseRead]);
        return site;

        async Task JoinAsync(Guid subject, Guid[] roles, string[]? permissions = null, DateTime? ends = null) =>
            (await members.AddMemberAsync(
                new NewTenantMember(tenant, subject, roles, permissions, AccessEndsAt: ends) { How = MembershipJoinHow.Direct, By = null }, Ct))
                .Should().BeTrue();
    }

    private async Task<Guid> MemberIdAsync(Site s, Guid subject) =>
        (await Members(s.Tenant).FindMemberAsync(s.Tenant, subject, Ct))!.Id;

    /// <summary>A request of <paramref name="caller"/>, authenticated on what they hold as it starts.</summary>
    private async Task<ControllerContext> StartAsync(Site s, Guid caller)
    {
        var (read, _) = await RequestMembership.ReadAsync(
            Members(s.Tenant), caller, s.Tenant, _clock.GetUtcNow().UtcDateTime, Ct);
        var http = MemberRequests.Start(
            TestRequestServices.Build(clamped: false, also: services => services.AddSingleton<TimeProvider>(_clock).AddActiveSubjects()),
            read);
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("site.example.test");
        return new ControllerContext { HttpContext = http };
    }

    private MemberInviteController MemberActions(Site s, ControllerContext request)
    {
        var contexts = Contexts(s.Tenant);
        var token = Guid.NewGuid().ToString("N");
        var invites = new MemberInviteService(
            Members(s.Tenant), new MemberInviteRepository(contexts), Subjects(s.Tenant),
            Mock.Of<IJwtService>(j => j.GenerateRefreshToken() == token),
            Roles(s), _clock, TestDirectMembership.Build(contexts, _clock));
        return new MemberInviteController(
            invites, Tenants(s), Roles(s), Mock.Of<ITenantMemberService>(), SettableTenantAccessor.Resolved(s.Tenant), Members(s.Tenant))
        {
            ControllerContext = request,
        };
    }

    private RoleController RoleActions(Site s, ControllerContext request) =>
        new(Roles(s), SettableTenantAccessor.Resolved(s.Tenant)) { ControllerContext = request };

    private MembershipRequestController RequestActions(Site s, ControllerContext request)
    {
        var contexts = Contexts(s.Tenant);
        return new MembershipRequestController(
            new MembershipRequestService(
                new TenantRepository(contexts), Members(s.Tenant), Subjects(s.Tenant), contexts, Roles(s),
                Mock.Of<IInAppNotificationService>(), Mock.Of<IAuthAuditService>(), _clock,
                NullLogger<MembershipRequestService>.Instance, AccountLinkRoutes.Off, TestDirectMembership.Build(contexts, _clock)),
            SettableTenantAccessor.Resolved(s.Tenant))
        {
            ControllerContext = request,
        };
    }

    private async Task<IActionResult> SetPermissionsAsync(Site s, ControllerContext request, params string[] permissions) =>
        await MemberActions(s, request).UpdateMember(
            await MemberIdAsync(s, s.Target), new UpdateMemberRequest { DirectPermissions = [.. permissions] }, _clock, Ct);

    private Task<IActionResult> EditNightAsync(Site s, ControllerContext request, params string[] permissions) =>
        RoleActions(s, request).UpdateRole(
            s.Night, new UpdateRoleRequest("Night", null, [.. permissions]), Ct);

    private async Task<IActionResult> PauseAsync(Site s, ControllerContext request) =>
        await MemberActions(s, request).PauseMember(await MemberIdAsync(s, s.Target), Ct);

    private async Task<IActionResult> ResumeAsync(Site s, ControllerContext request) =>
        await MemberActions(s, request).ResumeMember(await MemberIdAsync(s, s.Target), Ct);

    private Func<Task> PauseCaller(Site s) => async () =>
        (await Tenants(s).SetMemberPausedAsync(s.Tenant, await MemberIdAsync(s, s.Caller), paused: true, allows: null, caller: null, Ct))
            .Should().Be(MemberPauseOutcome.Done);

    /// <summary>Runs <paramref name="act"/>, which a site administrator may do; what it gives, a caretaker holds too.</summary>
    private Task<IActionResult> RunAsync(Act act, Site s, ControllerContext request) => act switch
    {
        Act.ChangePermissions => SetPermissionsAsync(s, request, Scope.GlucoseRead, Scope.TreatmentsRead),
        Act.Remove => MemberActions(s, request).RemoveMember(s.Target, Ct),
        Act.EditRole => EditNightAsync(s, request, Scope.GlucoseRead, Scope.TreatmentsRead),
        Act.DeleteRole => RoleActions(s, request).DeleteRole(s.Night, Ct),
        Act.ApproveRequest => RequestActions(s, request).ApproveRequest(
            s.Request, new ApproveMembershipRequestRequest([s.Viewer]), _clock, Ct),
        Act.Invite => MemberActions(s, request).CreateInvite(new CreateMemberInviteRequest { RoleIds = [s.Viewer] }, _clock),
        Act.StepDown => MemberActions(s, request).StepDown(Ct),
        Act.Pause => PauseAsync(s, request),
        Act.Resume => ResumeAsync(s, request),
        _ => throw new ArgumentOutOfRangeException(nameof(act), act, null),
    };

    /// <summary>Everything the acts can change but the caller, for a refusal that must leave it alone.</summary>
    private async Task<string> StateAsync(Site s)
    {
        var members = Members(s.Tenant);
        var target = await members.FindMemberAsync(s.Tenant, s.Target, Ct);
        var night = await members.GetRoleAsync(s.Tenant, s.Night, Ct);
        var request = await members.FindLatestRequestAsync(s.Tenant, s.Requester, Ct);
        var invites = await new MemberInviteRepository(Contexts(s.Tenant)).GetForTenantAsync(s.Tenant, Ct);
        return string.Join(
            " | ",
            target is null ? "removed" : $"{string.Join(',', target.EffectivePermissions().Order())} paused {target.Pause?.At}",
            night is null ? "deleted" : string.Join(',', night.Permissions.Order()),
            request!.Status,
            $"{invites.Count} invites");
    }

    private Func<Task> ChangeCaller(Site s, MemberChange change) => async () =>
        (await Tenants(s).ChangeMemberAsync(s.Tenant, await MemberIdAsync(s, s.Caller), change, at: null, allows: null, caller: null, Ct))
            .Should().Be(OwnerGuardedChange.Changed);

    private Func<Task> LowerCaller(Site s, Guid from) =>
        ChangeCaller(s, new MemberChange { RemovedRoleIds = [from], AddedRoleIds = [s.Caretaker] });

    private Func<Task> RemoveCaller(Site s) => async () =>
        (await Tenants(s).RemoveMemberAsync(s.Tenant, s.Caller, allows: null, caller: null, Ct)).Ok.Should().BeTrue();

    /// <summary>
    /// Queues <paramref name="ahead"/> behind a lock <paramref name="hold"/> takes and <paramref name="change"/> behind
    /// that, then lets them run in that order and answers with the result of <paramref name="change"/>.
    /// </summary>
    private async Task<T> QueueAsync<T>(Site s, Func<NocturneDbContext, Task> hold, Func<Task> ahead, Func<Task<T>> change)
    {
        await using var holder = TestContexts.Context(database.AppConnectionString, s.Tenant);
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await hold(holder);

        var first = ahead();
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 1, first);
        var second = change();
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 2, first, second);

        await held.RollbackAsync(Ct);
        await Task.WhenAll(first, second).WaitAsync(Eventually.DefaultPatience);
        return await second;
    }

    /// <summary>Runs <paramref name="change"/>, which waits while <paramref name="ahead"/> changes the caller.</summary>
    private Task<T> AfterCallerChangesAsync<T>(Site s, Func<Task> ahead, Func<Task<T>> change) =>
        QueueAsync(s, holder => holder.LockMembershipAsync(s.Tenant, s.Caller, Ct), ahead, change);

    private static int? StatusOf(IActionResult result) => ((IStatusCodeActionResult)result).StatusCode;

    private static void ShouldRefuse(IActionResult result, string detail)
    {
        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        result.Should().BeAssignableTo<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(detail);
    }

    private static string DoesNotHold(string permission) => $"Cannot grant '{permission}' because the caller does not hold it.";

    [Theory]
    [InlineData(Act.ChangePermissions, StatusCodes.Status204NoContent)]
    [InlineData(Act.Remove, StatusCodes.Status204NoContent)]
    [InlineData(Act.EditRole, StatusCodes.Status200OK)]
    [InlineData(Act.DeleteRole, StatusCodes.Status204NoContent)]
    [InlineData(Act.ApproveRequest, StatusCodes.Status200OK)]
    [InlineData(Act.Invite, StatusCodes.Status201Created)]
    [InlineData(Act.StepDown, StatusCodes.Status204NoContent)]
    [InlineData(Act.Pause, StatusCodes.Status204NoContent)]
    [InlineData(Act.Resume, StatusCodes.Status204NoContent)]
    public async Task A_caller_who_keeps_their_access_makes_the_change(Act act, int status)
    {
        var s = await SeedAsync("kept");

        StatusOf(await RunAsync(act, s, await StartAsync(s, s.Caller))).Should().Be(status);
    }

    [Theory]
    [InlineData(Act.ChangePermissions)]
    [InlineData(Act.Remove)]
    [InlineData(Act.EditRole)]
    [InlineData(Act.DeleteRole)]
    [InlineData(Act.ApproveRequest)]
    [InlineData(Act.Invite)]
    [InlineData(Act.Pause)]
    [InlineData(Act.Resume)]
    public async Task A_caller_who_was_lowered_while_the_change_waited_gets_the_refusal_for_missing_access(Act act)
    {
        var s = await SeedAsync("lowered");
        var before = await StateAsync(s);
        var request = await StartAsync(s, s.Caller);

        var result = await AfterCallerChangesAsync(s, LowerCaller(s, s.Admin), () => RunAsync(act, s, request));

        result.Should().BeOfType<ScopeForbiddenResult>();
        (await StateAsync(s)).Should().Be(before);
    }

    [Theory]
    [InlineData(Act.ChangePermissions)]
    [InlineData(Act.Remove)]
    [InlineData(Act.EditRole)]
    [InlineData(Act.Pause)]
    [InlineData(Act.Resume)]
    public async Task A_caller_who_was_paused_while_the_change_waited_is_challenged(Act act)
    {
        var s = await SeedAsync("paused");
        var before = await StateAsync(s);
        var request = await StartAsync(s, s.Caller);

        var result = await AfterCallerChangesAsync(s, PauseCaller(s), () => RunAsync(act, s, request));

        result.Should().BeOfType<ChallengeResult>();
        (await StateAsync(s)).Should().Be(before);
    }

    [Fact]
    public async Task A_caller_who_was_paused_while_their_invite_waited_makes_none()
    {
        var s = await SeedAsync("paused-invite");
        var before = await StateAsync(s);
        var request = await StartAsync(s, s.Caller);

        var result = await AfterCallerChangesAsync(s, PauseCaller(s), () => RunAsync(Act.Invite, s, request));

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        (await StateAsync(s)).Should().Be(before);
    }

    [Theory]
    [InlineData(Act.ChangePermissions)]
    [InlineData(Act.EditRole)]
    [InlineData(Act.StepDown)]
    public async Task A_caller_who_was_removed_while_the_change_waited_is_challenged(Act act)
    {
        var s = await SeedAsync("removed");
        var before = await StateAsync(s);
        var request = await StartAsync(s, s.Caller);

        var result = await AfterCallerChangesAsync(s, RemoveCaller(s), () => RunAsync(act, s, request));

        result.Should().BeOfType<ChallengeResult>();
        (await StateAsync(s)).Should().Be(before);
    }

    [Fact]
    public async Task A_caller_whose_account_was_deactivated_while_the_change_waited_is_challenged()
    {
        var s = await SeedAsync("deactivated");
        var before = await StateAsync(s);
        var request = await StartAsync(s, s.Caller);
        await using var holder = TestContexts.Context(database.AppConnectionString, s.Tenant);
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await holder.LockTenantOwnersAsync(s.Tenant, Ct);

        var change = RunAsync(Act.Remove, s, request);
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 1, change);
        await using (var admin = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString))
            await admin.ExecuteAsync($"UPDATE subjects SET is_active = false WHERE id = '{s.Caller}'");
        await held.RollbackAsync(Ct);

        (await change.WaitAsync(Eventually.DefaultPatience)).Should().BeOfType<ChallengeResult>();
        (await StateAsync(s)).Should().Be(before);
    }

    [Theory]
    [InlineData(Act.ChangePermissions)]
    [InlineData(Act.EditRole)]
    public async Task A_caller_gives_only_what_they_still_hold_once_the_change_runs(Act act)
    {
        var s = await SeedAsync("gives");
        var before = await StateAsync(s);
        var request = await StartAsync(s, s.Caller);

        var result = await AfterCallerChangesAsync(s, KeepManaging(s), () => RunAsync(act, s, request));

        ShouldRefuse(result, DoesNotHold(Scope.TreatmentsRead));
        (await StateAsync(s)).Should().Be(before);
    }

    [Fact]
    public async Task An_invite_gives_only_what_its_maker_still_holds_once_it_is_made()
    {
        var s = await SeedAsync("invites");
        var before = await StateAsync(s);
        var request = await StartAsync(s, s.Caller);
        var invite = new CreateMemberInviteRequest { DirectPermissions = [Scope.TreatmentsRead] };

        var make = () => AfterCallerChangesAsync(s, KeepManaging(s), () => MemberActions(s, request).CreateInvite(invite, _clock));

        await make.Should().ThrowAsync<InputRefusedException>().WithMessage(DoesNotHold(Scope.TreatmentsRead));
        (await StateAsync(s)).Should().Be(before);
    }

    [Fact]
    public async Task A_change_within_the_lower_access_is_made()
    {
        var s = await SeedAsync("within");
        var request = await StartAsync(s, s.Caller);

        var result = await AfterCallerChangesAsync(
            s, KeepManaging(s), () => SetPermissionsAsync(s, request, Scope.GlucoseRead, Scope.MembersInvite));

        result.Should().BeOfType<NoContentResult>();
        (await Members(s.Tenant).FindMemberAsync(s.Tenant, s.Target, Ct))!.DirectPermissions
            .Should().BeEquivalentTo([Scope.GlucoseRead, Scope.MembersInvite]);
    }

    private Func<Task> KeepManaging(Site s, bool limited = false) => ChangeCaller(
        s,
        new MemberChange
        {
            RemovedRoleIds = [s.Admin],
            DirectPermissions = new MemberPermissionsChange([], KeptByManager),
            LimitTo24Hours = limited ? true : null,
        });

    [Fact]
    public async Task A_caller_limited_to_24_hours_meanwhile_does_not_remove_a_member_who_reads_more()
    {
        var s = await SeedAsync("limited");
        var request = await StartAsync(s, s.Caller);

        var result = await AfterCallerChangesAsync(s, KeepManaging(s, limited: true), () => RunAsync(Act.Remove, s, request));

        ShouldRefuse(result, HttpContextExtensions.MemberReadsMoreHistoryDetail);
    }

    [Fact]
    public async Task A_caller_given_an_end_meanwhile_does_not_remove_a_member_who_stays_longer()
    {
        var s = await SeedAsync("ends");
        var request = await StartAsync(s, s.Caller);
        var end = new MemberChange { AccessEnd = new MemberAccessEnd(Now.UtcDateTime.AddDays(5)) };

        var result = await AfterCallerChangesAsync(s, ChangeCaller(s, end), () => RunAsync(Act.Remove, s, request));

        ShouldRefuse(result, HttpContextExtensions.MemberOutlastsCallerDetail);
    }

    [Fact]
    public async Task A_caller_whose_role_was_edited_meanwhile_is_judged_on_the_edited_role()
    {
        var s = await SeedAsync("role", callerCustomRole: KeptByManager);
        var before = await StateAsync(s);
        var request = await StartAsync(s, s.Caller);
        var helpers = (await Members(s.Tenant).FindRoleIdBySlugAsync(s.Tenant, "helpers", Ct))!.Value;

        var result = await QueueAsync(
            s,
            holder => holder.LockTenantOwnersAsync(s.Tenant, Ct),
            async () => (await Roles(s).UpdateRoleAsync(
                s.Tenant, helpers, "Helpers", null, [Scope.GlucoseRead], new TenantRoleRead("Helpers", null, KeptByManager), [Scope.FullAccess], editor: null, allows: null, Ct))!
                .Role.Should().NotBeNull(),
            () => RunAsync(Act.Remove, s, request));

        result.Should().BeOfType<ScopeForbiddenResult>();
        (await StateAsync(s)).Should().Be(before);
    }

    /// <summary>The edit changes nothing the caller could not give when it is read, and does once it runs.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_role_edit_is_judged_on_what_the_role_holds_once_it_runs(bool adds)
    {
        var s = await SeedAsync("role-now");
        TenantRoleRead narrow = new("Night", null, [Scope.GlucoseRead]), wide = new("Night", null, [Scope.GlucoseRead, Scope.AuditManage]);
        var (from, to) = adds ? (wide, narrow) : (narrow, wide);
        async Task StoreAsync(TenantRoleRead role, TenantRoleRead read) =>
            (await Roles(s).UpdateRoleAsync(
                s.Tenant, s.Night, role.Name, null, [.. role.Permissions], read, [Scope.FullAccess], editor: null, allows: null, Ct))!
                .Ok.Should().BeTrue();
        await StoreAsync(from, narrow);
        var request = await StartAsync(s, s.Caller);

        var result = await QueueAsync(
            s,
            holder => holder.LockTenantOwnersAsync(s.Tenant, Ct),
            () => StoreAsync(to, from),
            () => RoleActions(s, request).UpdateRole(
                s.Night, new UpdateRoleRequest("Night", null, [.. from.Permissions], new SeenRole("Night", null, [.. to.Permissions])), Ct));

        ShouldRefuse(result, adds ? DoesNotHold(Scope.AuditManage) : HttpContextExtensions.UngrantablePermissionRemovalDetail);
        (await Members(s.Tenant).GetRoleAsync(s.Tenant, s.Night, Ct))!.Permissions.Should().BeEquivalentTo(to.Permissions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_with_a_team_is_judged_on_the_reasons_in_force_once_the_change_runs(bool directEnds)
    {
        var ends = Now.UtcDateTime.AddHours(1);
        var s = await SeedAsync("reasons", callerEnds: directEnds ? ends : null);
        await TeamReasonSeeds.GiveAsync(
            database, Now.UtcDateTime, s.Tenant, s.Caller, s.Caretaker, "Clinic", endsAt: directEnds ? null : ends);
        var request = await StartAsync(s, s.Caller);

        _clock.Advance(TimeSpan.FromHours(2));
        var result = await RunAsync(Act.DeleteRole, s, request);

        if (directEnds)
            result.Should().BeOfType<ScopeForbiddenResult>();
        else
            result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task An_access_request_is_approved_only_with_what_the_approver_still_holds()
    {
        var s = await SeedAsync("access-request");
        var person = await Subjects(s.Tenant).CreateAsync(
            new NewSubject(
                "access-request-person", IsActive: false, ApprovalStatus: nameof(ApprovalStatus.Pending),
                AccessRequestTenantId: s.Tenant), Ct);
        var request = await StartAsync(s, s.Caller);
        request.HttpContext.RequestServices = TestRequestServices.Build(clamped: false, also: services => services
            .AddSingleton<TimeProvider>(_clock).AddActiveSubjects()
            .AddSingleton<ITenantMemberService>(new TenantMemberService(Members(s.Tenant), _clock)));
        var controller = new AccessRequestController(
            Subjects(s.Tenant), Mock.Of<ISubjectDeletion>(),
            new AccessRequestService(
                Subjects(s.Tenant), Members(s.Tenant), new TenantRepository(Contexts(s.Tenant)), Roles(s), _clock, NullLogger<AccessRequestService>.Instance,
                TestDirectMembership.Build(Contexts(s.Tenant), _clock)),
            Roles(s), NullLogger<AccessRequestController>.Instance)
        {
            ControllerContext = request,
        };

        var result = await AfterCallerChangesAsync(
            s, LowerCaller(s, s.Admin),
            () => controller.Approve(person, new ApproveAccessRequestRequest { DirectPermissions = [Scope.SharingManage] }, Ct));

        ShouldRefuse(result, DoesNotHold(Scope.SharingManage));
        (await Subjects(s.Tenant).GetAsync(person, Ct))!.ApprovalStatus.Should().Be(nameof(ApprovalStatus.Pending));
        (await Members(s.Tenant).FindMemberAsync(s.Tenant, person, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_who_is_no_owner_any_more_changes_no_member_as_an_owner(bool adds)
    {
        var s = await SeedAsync("owner-route", callerRole: RoleSeeds.Owner);
        var before = await StateAsync(s);
        var controller = new TenantController(Tenants(s), Roles(s)) { ControllerContext = await StartAsync(s, s.Caller) };

        var result = await AfterCallerChangesAsync(
            s, LowerCaller(s, s.OwnerRole),
            () => adds
                ? controller.AddMember(s.Tenant, new AddMemberRequest(s.Requester, [s.Viewer]), Ct)
                : controller.RemoveMember(s.Tenant, s.Target, Ct));

        result.Should().BeOfType<ForbidResult>();
        (await StateAsync(s)).Should().Be(before);
        (await Members(s.Tenant).FindMemberAsync(s.Tenant, s.Requester, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Two_people_who_change_each_other_at_once_are_decided_one_after_the_other(
        bool peerFirst, bool firstRemoves, bool secondRemoves)
    {
        var s = await SeedAsync("each-other");
        var (first, second) = peerFirst ? (s.Peer, s.Caller) : (s.Caller, s.Peer);
        var firstRequest = await StartAsync(s, first);
        var secondRequest = await StartAsync(s, second);
        IActionResult? made = null;

        var refused = await QueueAsync(
            s,
            holder => holder.LockMembershipAsync(s.Tenant, second, Ct),
            async () => made = await ChangeOtherAsync(s, firstRequest, second, firstRemoves),
            () => ChangeOtherAsync(s, secondRequest, first, secondRemoves));

        made.Should().BeOfType<NoContentResult>();
        if (firstRemoves)
            refused.Should().BeOfType<ChallengeResult>();
        else
            refused.Should().BeOfType<ScopeForbiddenResult>();
        (await Members(s.Tenant).FindMemberAsync(s.Tenant, first, Ct))!.Roles.Select(r => r.RoleId).Should().Equal(s.Admin);
    }

    [Fact]
    public async Task Two_people_who_change_each_other_in_no_set_order_leave_one_change_made()
    {
        for (var round = 0; round < 5; round++)
        {
            var s = await SeedAsync($"no-order-{round}");
            var callers = await StartAsync(s, s.Caller);
            var peers = await StartAsync(s, s.Peer);

            var results = await Task.WhenAll(
                    Task.Run(() => ChangeOtherAsync(s, callers, s.Peer, removes: false)),
                    Task.Run(() => ChangeOtherAsync(s, peers, s.Caller, removes: false)))
                .WaitAsync(Eventually.DefaultPatience);

            results.OfType<NoContentResult>().Should().ContainSingle();
            results.OfType<ScopeForbiddenResult>().Should().ContainSingle();
        }
    }

    private async Task<IActionResult> ChangeOtherAsync(Site s, ControllerContext request, Guid other, bool removes) => removes
        ? await MemberActions(s, request).RemoveMember(other, Ct)
        : await MemberActions(s, request).SetMemberRoles(
            await MemberIdAsync(s, other), new SetMemberRolesRequest([s.Viewer]), Ct);

    /// <summary>A lapse holds a member's own lock and no other, so a change the member makes must not wait for it.</summary>
    [Fact]
    public async Task A_change_does_not_wait_for_the_lock_of_its_callers_own_membership()
    {
        var s = await SeedAsync("own-lock");
        var request = await StartAsync(s, s.Caller);
        await using var holder = TestContexts.Context(database.AppConnectionString, s.Tenant);
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await holder.LockMembershipAsync(s.Tenant, s.Caller, Ct);

        (await RunAsync(Act.Remove, s, request).WaitAsync(Eventually.DefaultPatience)).Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task Reading_the_caller_again_costs_one_statement()
    {
        var without = await StatementsAsync(_ => null);
        var with = await StatementsAsync(s => new CallerStanding(s.Caller, _clock, _ => true));

        with.Should().HaveCount(without.Count + 1);

        async Task<IReadOnlyList<string>> StatementsAsync(Func<Site, CallerStanding?> caller)
        {
            var s = await SeedAsync("statements");
            var target = await MemberIdAsync(s, s.Target);
            var recorder = new StatementRecorder();
            var change = new MemberChange { AddedRoleIds = [s.Viewer] };
            (await Tenants(s, recorder).ChangeMemberAsync(s.Tenant, target, change, at: null, allows: null, caller(s), Ct))
                .Should().Be(OwnerGuardedChange.Changed);
            return recorder.All;
        }
    }
}
