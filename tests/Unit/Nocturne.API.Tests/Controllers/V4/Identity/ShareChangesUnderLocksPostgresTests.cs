using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Models.Responses;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// A change to the public share is decided on the share and on the caller as they are under the locks of the change, on
/// PostgreSQL under the runtime role: each race queues both changes at a held lock before either can run.
/// </summary>
[Trait("Category", "Integration")]
public class ShareChangesUnderLocksPostgresTests(ShareChangesUnderLocksPostgresTests.Database database)
    : IClassFixture<ShareChangesUnderLocksPostgresTests.Database>
{
    private const string FirstToken = "aaaaaaaaaaaaaaaa";
    private const string SecondToken = "bbbbbbbbbbbbbbbb";

    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>What a caller who runs the share holds without the site settings, which exempt from the 24-hour limit.</summary>
    private static readonly string[] SharingOnly = [Scope.SharingManage, Scope.GlucoseRead, Scope.TreatmentsRead];

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public sealed class Database() : MigratedDatabase("share_under_locks");

    public enum Act
    {
        Rotate,
        Replace,
        TurnOn,
        TurnOff,
        SetScopes,
        SwitchScope,
        GiveFullHistory,
    }

    private sealed record Site(Guid Tenant, Guid Caller, Guid Public, Guid Admin, Guid Caretaker);

    private SuppliedContextFactory Contexts(Guid tenant, FirstTransactionFault? fault = null) => new(() => fault is null
        ? TestContexts.Context(database.AppConnectionString, tenant)
        : TestContexts.Context(
            database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))));

    private TenantMembershipRepository Members(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off);

    private ShareTokenCacheService Tokens(Site s) =>
        new(_cache, new TenantRepository(Contexts(s.Tenant)), NullLogger<ShareTokenCacheService>.Instance);

    private PublicAccessCacheService PublicAccess(Site s) =>
        new(_cache, Members(s.Tenant), NullLogger<PublicAccessCacheService>.Instance);

    private ShareLinkService Shares(Site s, string? mints = null, FirstTransactionFault? fault = null)
    {
        var contexts = Contexts(s.Tenant, fault);
        return new ShareLinkService(
            contexts, new TenantRepository(contexts), new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            mints is null ? new ShareTokenGenerator() : Mock.Of<IShareTokenGenerator>(g => g.Generate() == mints),
            Tokens(s), PublicAccess(s),
            Mock.Of<ISecretEncryptionService>(), NullLogger<ShareLinkService>.Instance,
            Options.Create(new BaseDomainOptions { BaseDomain = "example.test" }), AccountLinkRoutes.Off);
    }

    /// <summary>A site that shares glucose for 24 hours, and a caller who may change that.</summary>
    private async Task<Site> SeedAsync(string slug, string[]? callerPermissions = null, bool callerLimited = false)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"{slug}-{tenant:N}", "share-under-locks");
        var members = Members(tenant);
        await members.SeedRolesAsync(tenant, Ct);
        var subjects = new SubjectRepository(Contexts(Guid.Empty), AccountLinkRoutes.Off, time: TimeProvider.System);
        var site = new Site(
            tenant,
            await subjects.CreateAsync(new NewSubject($"{slug}-caller"), Ct),
            (await subjects.FindSystemSubjectAsync(PublicSubjectFilter.PublicSubjectName, Ct))?.Id
                ?? await subjects.CreateAsync(new NewSubject(PublicSubjectFilter.PublicSubjectName, IsSystemSubject: true), Ct),
            (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Admin, Ct))!.Value,
            (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Caretaker, Ct))!.Value);

        await JoinAsync(new NewTenantMember(
            tenant, site.Caller, callerPermissions is null ? [site.Admin] : [], callerPermissions, LimitTo24Hours: callerLimited)
        {
            How = MembershipJoinHow.Direct,
            By = null,
        });
        await JoinAsync(new NewTenantMember(tenant, site.Public, []) { How = MembershipJoinHow.Direct, By = null });
        await Shares(site).RotateAsync(tenant);
        return site;

        async Task JoinAsync(NewTenantMember member) => (await members.AddMemberAsync(member, Ct)).Should().BeTrue();
    }

    /// <summary>The caller's request, authenticated on what they hold as it starts.</summary>
    private async Task<ShareLinkController> StartAsync(Site s, FirstTransactionFault? fault = null)
    {
        var (read, _) = await RequestMembership.ReadAsync(
            Members(s.Tenant), s.Caller, s.Tenant, _clock.GetUtcNow().UtcDateTime, Ct);
        return new ShareLinkController(
            Shares(s, fault: fault), SettableTenantAccessor.Resolved(s.Tenant), Mock.Of<IAuthAuditService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = MemberRequests.Start(
                    TestRequestServices.Build(
                        clamped: false, also: services => services.AddSingleton<TimeProvider>(_clock).AddActiveSubjects()),
                    read),
            },
        };
    }

    private static async Task<IActionResult> RunAsync(Act act, ShareLinkController request) => (act switch
    {
        Act.Rotate => await request.RotateShareLink(ct: Ct),
        Act.Replace => await request.RotateShareLink(replace: true, ct: Ct),
        Act.TurnOn => await request.RotateShareLink(replace: false, ct: Ct),
        Act.TurnOff => await request.DisableShareLink(Ct),
        Act.SetScopes => await request.SetShareLinkScopes(new SetShareScopesRequest([Scope.GlucoseRead, Scope.TreatmentsRead]), Ct),
        Act.SwitchScope => await request.SetShareLinkScope(Scope.TreatmentsRead, new SetShareScopeRequest(true), Ct),
        Act.GiveFullHistory => await request.SetShareLinkFullHistory(new SetShareFullHistoryRequest(true), Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(act), act, null),
    }).Result!;

    /// <summary>Everything the acts can change, for a refusal that must leave it alone.</summary>
    private async Task<string> StateAsync(Site s)
    {
        var tenant = await new TenantRepository(Contexts(s.Tenant)).GetAsync(s.Tenant, Ct);
        var link = await Shares(s).GetAsync(s.Tenant, Ct);
        return $"{tenant!.ShareTokenHash} | {string.Join(',', link.Scopes.Order())} | {link.FullHistory}";
    }

    private Func<Task> ChangeCaller(Site s, MemberChange change) => async () =>
        (await TestTenantService.Build(Contexts(s.Tenant), time: _clock).ChangeMemberAsync(
            s.Tenant, (await Members(s.Tenant).FindMemberAsync(s.Tenant, s.Caller, Ct))!.Id, change,
            at: null, allows: null, caller: null, Ct)).Should().Be(OwnerGuardedChange.Changed);

    /// <summary>
    /// Queues <paramref name="ahead"/> behind the lock of <paramref name="subject"/>'s membership and
    /// <paramref name="change"/> behind that, then lets them run in that order and answers with the result of
    /// <paramref name="change"/>.
    /// </summary>
    private Task<T> QueueAsync<T>(Site s, Guid subject, Func<Task> ahead, Func<Task<T>> change) =>
        QueueAsync(s, holder => holder.LockMembershipAsync(s.Tenant, subject, Ct), ahead, change);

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

    private static string TokenOf(ShareLinkDto link) => new Uri(link.Url!).Host.Split('.')[0];

    private static ShareLinkDto LinkOf(IActionResult result) =>
        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ShareLinkDto>().Subject;

    private static void ShouldRefuseMoreHistory(IActionResult result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(HttpContextExtensions.HistoryCeilingDetail);
    }

    [Theory]
    [InlineData(Act.Rotate)]
    [InlineData(Act.TurnOff)]
    [InlineData(Act.SetScopes)]
    [InlineData(Act.SwitchScope)]
    [InlineData(Act.GiveFullHistory)]
    public async Task A_caller_who_keeps_their_access_makes_the_change_and_reads_it_back(Act act)
    {
        var s = await SeedAsync("kept");
        var before = await StateAsync(s);

        var link = LinkOf(await RunAsync(act, await StartAsync(s)));

        (await StateAsync(s)).Should().NotBe(before);
        var stored = await Shares(s).GetAsync(s.Tenant, Ct);
        link.Should().BeEquivalentTo(stored, o => o.Excluding(l => l.Url));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_link_and_new_scopes_at_once_are_both_kept(bool rotateFirst)
    {
        var s = await SeedAsync("both");
        var rotating = await StartAsync(s);
        var editing = await StartAsync(s);
        ShareLinkDto? rotated = null;
        ShareLinkDto? edited = null;
        Func<Task<ShareLinkDto>> rotate = async () => rotated = LinkOf(await RunAsync(Act.Rotate, rotating));
        Func<Task<ShareLinkDto>> edit = async () => edited = LinkOf(await RunAsync(Act.SetScopes, editing));

        await QueueAsync(s, s.Public, rotateFirst ? rotate : edit, rotateFirst ? edit : rotate);

        string[] chosen = [Scope.GlucoseRead, Scope.TreatmentsRead];
        (await Tokens(s).ResolveByTokenAsync(TokenOf(rotated!))).Should().NotBeNull();
        (await Shares(s).GetAsync(s.Tenant, Ct)).Scopes.Should().BeEquivalentTo(chosen);
        edited!.Scopes.Should().BeEquivalentTo(chosen);
        rotated!.Scopes.Should().BeEquivalentTo(rotateFirst ? [Scope.GlucoseRead] : chosen);
    }

    /// <summary>One turns food off while the other, which still reads it as shared, turns devices on.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_switches_at_once_are_both_kept(bool offFirst)
    {
        var s = await SeedAsync("two-switches");
        await Shares(s).SetScopesAsync(s.Tenant, [Scope.GlucoseRead, Scope.FoodRead]);
        var (one, other) = (await StartAsync(s), await StartAsync(s));
        Func<Task<ShareLinkDto>> off = async () => LinkOf(
            (await one.SetShareLinkScope(Scope.FoodRead, new SetShareScopeRequest(false), Ct)).Result!);
        Func<Task<ShareLinkDto>> on = async () => LinkOf(
            (await other.SetShareLinkScope(Scope.DevicesRead, new SetShareScopeRequest(true), Ct)).Result!);

        var last = await QueueAsync(s, s.Public, offFirst ? off : on, offFirst ? on : off);

        last.Scopes.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.DevicesRead]);
        (await Shares(s).GetAsync(s.Tenant, Ct)).Scopes.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.DevicesRead]);
    }

    /// <summary>The link gains food, which the caller cannot read, while their switch waits for its locks.</summary>
    [Fact]
    public async Task A_switch_is_judged_on_what_the_link_shares_under_the_locks()
    {
        var s = await SeedAsync("switch-judged", SharingOnly);
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Public, () => Shares(s).SwitchScopeAsync(s.Tenant, Scope.FoodRead, shared: true),
            () => RunAsync(Act.SwitchScope, request));

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Contain($"'{Scope.FoodRead}'");
        (await Shares(s).GetAsync(s.Tenant, Ct)).Scopes.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.FoodRead]);
    }

    [Fact]
    public async Task A_new_link_made_while_the_share_is_turned_off_starts_from_the_defaults()
    {
        var s = await SeedAsync("off-then-on");
        await Shares(s).SetScopesAsync(s.Tenant, [Scope.GlucoseRead, Scope.TreatmentsRead]);
        await Shares(s).SetFullHistoryAsync(s.Tenant, fullHistory: true);

        var link = await QueueAsync(
            s, s.Public, () => Shares(s).DisableAsync(s.Tenant), () => Shares(s).RotateAsync(s.Tenant));

        link.Scopes.Should().BeEquivalentTo(Scope.DefaultPublicShareScopes);
        link.FullHistory.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_evicts_the_link_it_replaced_not_the_one_it_found_when_it_started(bool rotates)
    {
        var s = await SeedAsync("evicts");

        await QueueAsync(
            s, s.Public,
            async () =>
            {
                // Cached before the link is stored, so the change that waits is the only one that can evict it.
                _cache.Set(
                    $"share-token:{CredentialHash.ShareToken(FirstToken)}", new TenantContext(s.Tenant, "cached", "Cached", true, false));
                (await Tokens(s).ResolveWithoutRecordingAccessAsync(FirstToken, Ct))!.Slug.Should().Be("cached");
                await Shares(s, mints: FirstToken).RotateAsync(s.Tenant);
            },
            () => rotates ? Shares(s, mints: SecondToken).RotateAsync(s.Tenant) : Shares(s).DisableAsync(s.Tenant));

        (await Tokens(s).ResolveWithoutRecordingAccessAsync(FirstToken, Ct)).Should().BeNull();
        (await Tokens(s).ResolveWithoutRecordingAccessAsync(SecondToken, Ct) is not null).Should().Be(rotates);
        await Shares(s).DisableAsync(s.Tenant);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_change_of_the_site_evicts_the_link_or_address_it_replaced_not_the_one_it_found_when_it_started(
        bool renamed, bool deletes)
    {
        var s = await SeedAsync("site");
        var address = $"moved-{s.Tenant:N}"[..20];
        var key = renamed
            ? TenantResolutionMiddleware.TenantCacheKey(address) : $"share-token:{CredentialHash.ShareToken(FirstToken)}";
        var cached = new WhenCommitting(() => _cache.Set(key, new TenantContext(s.Tenant, address, "Cached", true, false)));
        var changing = new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, s.Tenant, [cached]));

        await QueueAsync(
            s, holder => holder.LockTenantOwnersAsync(s.Tenant, Ct),
            async () =>
            {
                if (renamed)
                    (await TestTenantService.Build(Contexts(s.Tenant)).ChangeSlugAsync(s.Tenant, address)).IsValid.Should().BeTrue();
                else
                    await Shares(s, mints: FirstToken).RotateAsync(s.Tenant);
            },
            async () =>
            {
                var service = TestTenantService.Build(changing, cache: _cache);
                if (deletes)
                    await service.DeleteAsync(s.Tenant);
                else
                    await service.UpdateAsync(s.Tenant, "Site", isActive: false);
                return true;
            });

        cached.Ran.Should().BeTrue();
        _cache.TryGetValue(key, out _).Should().BeFalse();
        if (!deletes)
            await Shares(s).DisableAsync(s.Tenant);
    }

    private sealed class WhenCommitting(Action act) : DbTransactionInterceptor
    {
        public bool Ran { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Ran = true;
            act();
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_new_link_whose_transaction_ran_again_is_the_stored_one_and_the_old_link_stops(TransactionFault at)
    {
        var s = await SeedAsync("again");
        var old = TokenOf(await Shares(s).RotateAsync(s.Tenant));
        (await Tokens(s).ResolveByTokenAsync(old)).Should().NotBeNull();
        var fault = new FirstTransactionFault(at);

        var link = await Shares(s, fault: fault).RotateAsync(s.Tenant);

        fault.Fired.Should().BeTrue();
        (await Tokens(s).ResolveByTokenAsync(TokenOf(link))).Should().NotBeNull();
        (await Tokens(s).ResolveByTokenAsync(old)).Should().BeNull();
    }

    /// <summary>
    /// The commit lands and reports failure, and by the second run the caller, or the share, has changed so that the
    /// new link is refused.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_old_link_stops_when_a_new_link_was_stored_and_its_second_run_is_refused(bool callerLowered)
    {
        var s = callerLowered ? await SeedAsync("stored-lowered") : await SeedAsync("stored-widened", SharingOnly, callerLimited: true);
        var old = TokenOf(await Shares(s).RotateAsync(s.Tenant));
        (await Tokens(s).ResolveByTokenAsync(old)).Should().NotBeNull();
        var before = await StateAsync(s);
        var fault = new FirstTransactionFault(
            TransactionFault.AfterCommit,
            callerLowered
                ? ChangeCaller(s, new MemberChange { RemovedRoleIds = [s.Admin], AddedRoleIds = [s.Caretaker] })
                : () => Shares(s).SetFullHistoryAsync(s.Tenant, fullHistory: true));

        var result = await RunAsync(Act.Rotate, await StartAsync(s, fault));

        fault.Fired.Should().BeTrue();
        if (callerLowered)
            result.Should().BeOfType<ScopeForbiddenResult>();
        else
            ShouldRefuseMoreHistory(result);
        (await StateAsync(s)).Should().NotBe(before);
        (await Tokens(s).ResolveByTokenAsync(old)).Should().BeNull();
    }

    [Fact]
    public async Task A_turn_off_cancelled_once_its_commit_landed_still_clears_both_caches()
    {
        var s = await SeedAsync("cancelled");
        var old = TokenOf(await Shares(s).RotateAsync(s.Tenant));
        (await Tokens(s).ResolveByTokenAsync(old)).Should().NotBeNull();
        (await PublicAccess(s).GetPublicAccessAsync(s.Tenant)).Should().NotBeNull();
        using var request = new CancellationTokenSource();
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, () =>
        {
            request.Cancel();
            return Task.FromCanceled(request.Token);
        });

        var turnOff = () => Shares(s, fault: fault).DisableAsync(s.Tenant, caller: null, request.Token);

        await turnOff.Should().ThrowAsync<OperationCanceledException>();
        fault.Fired.Should().BeTrue();
        (await Tokens(s).ResolveByTokenAsync(old)).Should().BeNull();
        (await PublicAccess(s).GetPublicAccessAsync(s.Tenant)).Should().BeNull();
    }

    [Fact]
    public async Task A_view_of_the_old_link_that_meets_a_new_link_does_not_bring_the_old_one_back()
    {
        var s = await SeedAsync("viewed");
        var old = TokenOf(await Shares(s).RotateAsync(s.Tenant));

        var viewed = await QueueAsync(
            s,
            holder => holder.Database.ExecuteSqlAsync($"SELECT 1 FROM tenants WHERE id = {s.Tenant} FOR UPDATE", Ct),
            () => Shares(s).RotateAsync(s.Tenant),
            () => Tokens(s).ResolveByTokenAsync(old));

        viewed.Should().BeNull();
        (await Tokens(s).ResolveByTokenAsync(old)).Should().BeNull();
    }

    [Theory]
    [InlineData(Act.Rotate)]
    [InlineData(Act.TurnOff)]
    [InlineData(Act.SetScopes)]
    [InlineData(Act.SwitchScope)]
    [InlineData(Act.GiveFullHistory)]
    public async Task A_caller_who_was_lowered_while_the_change_waited_gets_the_refusal_for_missing_access(Act act)
    {
        var s = await SeedAsync("lowered");
        var before = await StateAsync(s);
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Caller, ChangeCaller(s, new MemberChange { RemovedRoleIds = [s.Admin], AddedRoleIds = [s.Caretaker] }),
            () => RunAsync(act, request));

        result.Should().BeOfType<ScopeForbiddenResult>();
        (await StateAsync(s)).Should().Be(before);
    }

    [Theory]
    [InlineData(Act.Rotate)]
    [InlineData(Act.TurnOff)]
    [InlineData(Act.SetScopes)]
    [InlineData(Act.SwitchScope)]
    [InlineData(Act.GiveFullHistory)]
    public async Task A_caller_who_was_removed_while_the_change_waited_is_challenged(Act act)
    {
        var s = await SeedAsync("removed");
        var before = await StateAsync(s);
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Caller,
            async () => (await TestTenantService.Build(Contexts(s.Tenant), time: _clock)
                .RemoveMemberAsync(s.Tenant, s.Caller, allows: null, caller: null, Ct)).Ok.Should().BeTrue(),
            () => RunAsync(act, request));

        result.Should().BeOfType<ChallengeResult>();
        (await StateAsync(s)).Should().Be(before);
    }

    [Theory]
    [InlineData(Act.Rotate)]
    [InlineData(Act.SetScopes)]
    [InlineData(Act.SwitchScope)]
    [InlineData(Act.GiveFullHistory)]
    public async Task A_caller_limited_to_24_hours_meanwhile_gives_no_more_history_than_that(Act act)
    {
        var s = await SeedAsync("limited", SharingOnly);
        if (act != Act.GiveFullHistory)
            await Shares(s).SetFullHistoryAsync(s.Tenant, fullHistory: true);
        var before = await StateAsync(s);
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Caller, ChangeCaller(s, new MemberChange { LimitTo24Hours = true }), () => RunAsync(act, request));

        ShouldRefuseMoreHistory(result);
        (await StateAsync(s)).Should().Be(before);
    }

    [Theory]
    [InlineData(Act.Rotate)]
    [InlineData(Act.GiveFullHistory)]
    public async Task A_caller_can_only_share_the_categories_they_can_read_when_the_link_gained_one_meanwhile(Act act)
    {
        var s = await SeedAsync("gained", [Scope.SharingManage, Scope.GlucoseRead]);
        var hash = (await new TenantRepository(Contexts(s.Tenant)).GetAsync(s.Tenant, Ct))!.ShareTokenHash;
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Public,
            async () => await Shares(s).SetScopesAsync(s.Tenant, [Scope.GlucoseRead, Scope.TreatmentsRead]),
            () => RunAsync(act, request));

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Title.Should().Be(GrantCeilingViolation.ExceedsGranter);
        (await new TenantRepository(Contexts(s.Tenant)).GetAsync(s.Tenant, Ct))!.ShareTokenHash.Should().Be(hash);
        (await Shares(s).GetAsync(s.Tenant, Ct)).FullHistory.Should().BeFalse();
    }

    /// <summary>The audit rows of the Public member of this site, whose subject every site of the database shares.</summary>
    private async Task<List<string>> PublicAuditAsync(Site s)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, s.Tenant);
        return await db.AuthAuditLog.AsNoTracking()
            .Where(r => r.TenantId == s.Tenant && r.TargetSubjectId == s.Public)
            .Select(r => r.EventType)
            .ToListAsync(Ct);
    }

    [Theory]
    [InlineData(Act.Replace, true)]
    [InlineData(Act.Replace, false)]
    [InlineData(Act.SetScopes, true)]
    [InlineData(Act.SwitchScope, true)]
    [InlineData(Act.SetScopes, false)]
    [InlineData(Act.SwitchScope, false)]
    [InlineData(Act.GiveFullHistory, true)]
    [InlineData(Act.GiveFullHistory, false)]
    public async Task A_link_is_not_replaced_and_what_it_shares_is_not_changed_once_it_is_off(Act act, bool turnedOffMeanwhile)
    {
        var s = await SeedAsync("off");
        var audited = await PublicAuditAsync(s);
        var request = await StartAsync(s);
        Func<Task> turnOff = () => Shares(s).DisableAsync(s.Tenant);

        IActionResult result;
        if (turnedOffMeanwhile)
        {
            result = await QueueAsync(s, s.Public, turnOff, () => RunAsync(act, request));
        }
        else
        {
            await turnOff();
            result = await RunAsync(act, request);
        }

        ShareLinkControllerTests.ShouldSayTheLinkIsOff(result);
        (await Shares(s).GetAsync(s.Tenant, Ct)).Enabled.Should().BeFalse();
        var member = (await Members(s.Tenant).FindPublicMemberAsync(s.Tenant, Ct))!;
        member.LimitTo24Hours.Should().BeTrue();
        member.EffectivePermissions().Should().BeEmpty();
        (await PublicAuditAsync(s)).Should().BeEquivalentTo(
            audited.Append(AuthAuditEventType.RoleRemoved), "turning off takes the one category away, and the refusal adds no row");
    }

    /// <summary>Two tabs show the same link, and both replace it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_does_not_replace_a_link_they_have_not_read(bool atOnce)
    {
        var s = await SeedAsync("named");
        var shown = (await Shares(s).GetAsync(s.Tenant, Ct)).LinkCreatedAt;
        shown.Should().NotBeNull();
        var firstRequest = await StartAsync(s);
        var secondRequest = await StartAsync(s);
        IActionResult? first = null;
        Func<Task> replaceFirst = async () => first = (await firstRequest.RotateShareLink(true, shown, Ct)).Result;
        Func<Task<IActionResult>> replaceSecond = async () => (await secondRequest.RotateShareLink(true, shown, Ct)).Result!;

        IActionResult second;
        if (atOnce)
        {
            second = await QueueAsync(s, s.Public, replaceFirst, replaceSecond);
        }
        else
        {
            await replaceFirst();
            second = await replaceSecond();
        }

        var sent = LinkOf(first!);
        ShareLinkControllerTests.ShouldSayTheLinkWasReplaced(second);
        (await Tokens(s).ResolveByTokenAsync(TokenOf(sent))).Should().NotBeNull();

        var again = LinkOf((await (await StartAsync(s)).RotateShareLink(true, sent.LinkCreatedAt, Ct)).Result!);
        (await Tokens(s).ResolveByTokenAsync(TokenOf(sent))).Should().BeNull();
        (await Tokens(s).ResolveByTokenAsync(TokenOf(again))).Should().NotBeNull();
    }

    /// <summary>The commit lands and reports failure, so the second run finds a link made at another time: its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_caller_whose_replacement_ran_again_gets_a_link_unless_another_replaced_theirs(bool replacedMeanwhile)
    {
        var s = await SeedAsync("named-again");
        var shown = (await Shares(s).GetAsync(s.Tenant, Ct)).LinkCreatedAt;
        ShareLinkDto? theirs = null;
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            if (replacedMeanwhile)
                theirs = await Shares(s).RotateAsync(s.Tenant);
        });

        var result = (await (await StartAsync(s, fault)).RotateShareLink(true, shown, Ct)).Result!;

        fault.Fired.Should().BeTrue();
        if (replacedMeanwhile)
            ShareLinkControllerTests.ShouldSayTheLinkWasReplaced(result);
        (await Tokens(s).ResolveByTokenAsync(TokenOf(theirs ?? LinkOf(result)))).Should().NotBeNull();
    }

    [Fact]
    public async Task Of_two_callers_who_turn_the_link_on_at_once_the_second_does_not_replace_the_link_of_the_first()
    {
        var s = await SeedAsync("on-twice");
        await Shares(s).DisableAsync(s.Tenant);
        var firstRequest = await StartAsync(s);
        var secondRequest = await StartAsync(s);
        IActionResult? first = null;

        var second = await QueueAsync(
            s, s.Public, async () => first = await RunAsync(Act.TurnOn, firstRequest), () => RunAsync(Act.TurnOn, secondRequest));

        (await Tokens(s).ResolveByTokenAsync(TokenOf(LinkOf(first!)))).Should().NotBeNull();
        (await Shares(s).GetAsync(s.Tenant, Ct)).LinkCreatedAt.Should().Be(LinkOf(first!).LinkCreatedAt);
        ShareLinkControllerTests.ShouldSayTheLinkIsOn(second);
    }

    [Fact]
    public async Task Turning_on_a_link_that_is_on_leaves_it_and_what_it_shares_alone()
    {
        var s = await SeedAsync("on-already");
        await Shares(s).SetScopesAsync(s.Tenant, [Scope.GlucoseRead, Scope.TreatmentsRead]);
        await Shares(s).SetFullHistoryAsync(s.Tenant, fullHistory: true);
        var before = await StateAsync(s);

        ShareLinkControllerTests.ShouldSayTheLinkIsOn(await RunAsync(Act.TurnOn, await StartAsync(s)));

        (await StateAsync(s)).Should().Be(before);
    }

    /// <summary>
    /// The commit that turned the link on lands and reports failure, so the second run finds a link that is on: its own,
    /// or the one another caller replaced it with.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_caller_whose_turn_on_ran_again_gets_a_link_unless_another_replaced_theirs(bool replacedMeanwhile)
    {
        var s = await SeedAsync("on-again-lost");
        await Shares(s).DisableAsync(s.Tenant);
        ShareLinkDto? theirs = null;
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            if (replacedMeanwhile)
                theirs = await Shares(s).RotateAsync(s.Tenant);
        });

        var result = await RunAsync(Act.TurnOn, await StartAsync(s, fault));

        fault.Fired.Should().BeTrue();
        if (replacedMeanwhile)
            ShareLinkControllerTests.ShouldSayTheLinkIsOn(result);
        (await Tokens(s).ResolveByTokenAsync(TokenOf(theirs ?? LinkOf(result)))).Should().NotBeNull();
    }

    [Fact]
    public async Task A_limited_caller_turns_on_a_link_that_had_full_history_before_it_was_turned_off()
    {
        var s = await SeedAsync("on-again", SharingOnly, callerLimited: true);
        await Shares(s).SetScopesAsync(s.Tenant, [Scope.GlucoseRead, Scope.TreatmentsRead]);
        await Shares(s).SetFullHistoryAsync(s.Tenant, fullHistory: true);

        ShouldRefuseMoreHistory(await RunAsync(Act.Rotate, await StartAsync(s)));
        LinkOf(await RunAsync(Act.TurnOff, await StartAsync(s))).Enabled.Should().BeFalse();

        var shown = LinkOf((await (await StartAsync(s)).GetShareLink(Ct)).Result!);
        shown.FullHistory.Should().BeFalse();
        shown.CallerMayNotAddScopes.Should().BeFalse();

        var link = LinkOf(await RunAsync(Act.Rotate, await StartAsync(s)));

        link.Enabled.Should().BeTrue();
        link.FullHistory.Should().BeFalse();
        link.Scopes.Should().BeEquivalentTo(shown.NewLinkScopes);
        (await Members(s.Tenant).FindPublicMemberAsync(s.Tenant, Ct))!.LimitTo24Hours.Should().BeTrue();
        (await Tokens(s).ResolveByTokenAsync(TokenOf(link))).Should().NotBeNull();
        ShouldRefuseMoreHistory(await RunAsync(Act.GiveFullHistory, await StartAsync(s)));
    }

    [Theory]
    [InlineData(Act.Rotate)]
    [InlineData(Act.SetScopes)]
    [InlineData(Act.SwitchScope)]
    public async Task A_limited_caller_is_refused_when_the_share_got_full_history_meanwhile(Act act)
    {
        var s = await SeedAsync("widened", SharingOnly, callerLimited: true);
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Public,
            async () => await Shares(s).SetFullHistoryAsync(s.Tenant, fullHistory: true),
            () => RunAsync(act, request));

        ShouldRefuseMoreHistory(result);
        (await StateAsync(s)).Should().EndWith($"| {Scope.GlucoseRead} | True");
    }
}
