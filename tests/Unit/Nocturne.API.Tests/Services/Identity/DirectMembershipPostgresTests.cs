using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// The protocol of <see cref="DirectMembership"/> on PostgreSQL under the runtime role: each kind of change against
/// each state a person can be in, and changes to one person at once, which are decided one after the other on what the
/// one before left.
/// </summary>
/// <remarks>
/// A person's first direct access is <see cref="RoleSeeds.Caretaker"/> with the 24-hour limit and a permission;
/// a join and a role change give <see cref="RoleSeeds.Viewer"/>, so what is left of the first shows.
/// </remarks>
[Trait("Category", "Integration")]
public class DirectMembershipPostgresTests(DirectMembershipPostgresTests.Database database)
    : IClassFixture<DirectMembershipPostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("direct_membership");

    public enum Held
    {
        Nothing,
        Direct,
        EndedDirect,
        Team,
        DirectAndTeam,
        EndedDirectAndTeam,
    }

    public enum Change
    {
        Join,
        Remove,
        End,
        Roles,
    }

    private sealed record Site(Guid Tenant, Guid Owner, Guid Person, Guid Viewer, Guid Caretaker, Guid Admin);

    private SuppliedContextFactory Contexts(Guid tenant, Guid? actor = null) => new(() =>
        TestContexts.Context(database.AppConnectionString, tenant)
            .ActingAs(actor is { } subject ? new TestAuditActor { SubjectId = subject } : null));

    private TenantMembershipRepository Members(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off);

    private SubjectRepository Subjects(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off, time: TimeProvider.System);

    private DirectMembership Membership(Site s, TeamStaffAnnouncer? announcer = null) =>
        TestDirectMembership.Build(Contexts(s.Tenant, s.Owner), new FakeTimeProvider(Now), announcer: announcer);

    private TenantService Tenants(Site s) =>
        TestTenantService.Build(Contexts(s.Tenant, s.Owner), time: new FakeTimeProvider(Now));

    private AccessRequestService Requests(Site s) => new(
        Subjects(s.Tenant),
        Members(s.Tenant),
        new TenantRepository(Contexts(s.Tenant, s.Owner)),
        Mock.Of<ITenantRoleService>(r => r.ValidateRoleGrantAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())
            == Task.FromResult(RoleGrantValidation.Valid)),
        new FakeTimeProvider(Now),
        NullLogger<AccessRequestService>.Instance,
        Membership(s));

    private async Task<Site> SeedAsync(string slug, Held held, bool pending = false)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"{slug}-{tenant:N}", "direct-membership");
        var members = Members(tenant);
        await members.SeedRolesAsync(tenant, Ct);
        async Task<Guid> RoleAsync(string role) => (await members.FindRoleIdBySlugAsync(tenant, role, Ct))!.Value;

        var site = new Site(
            tenant,
            await Subjects(tenant).CreateAsync(new NewSubject($"{slug}-owner"), Ct),
            await Subjects(tenant).CreateAsync(
                pending
                    ? new NewSubject($"{slug}-person", IsActive: false, ApprovalStatus: nameof(ApprovalStatus.Pending), AccessRequestTenantId: tenant)
                    : new NewSubject($"{slug}-person"),
                Ct),
            await RoleAsync(RoleSeeds.Viewer), await RoleAsync(RoleSeeds.Caretaker), await RoleAsync(RoleSeeds.Admin));
        (await members.AddMemberAsync(
            new NewTenantMember(tenant, site.Owner, [await RoleAsync(RoleSeeds.Owner)]) { How = MembershipJoinHow.Direct, By = null }, Ct))
            .Should().BeTrue();
        // The owner answers the access request, which only a platform administrator may.
        if (pending)
            await Subjects(tenant).UpdateAsync(site.Owner, new SubjectEdit(IsPlatformAdmin: true), Ct);

        if (held is not (Held.Nothing or Held.Team))
        {
            var ended = held is Held.EndedDirect or Held.EndedDirectAndTeam;
            (await members.AddMemberAsync(
                new NewTenantMember(
                    tenant, site.Person, [site.Caretaker], [Scope.ReportsRead], LimitTo24Hours: true,
                    AccessEndsAt: ended ? Now.UtcDateTime.AddDays(-1) : null) { How = MembershipJoinHow.Direct, By = null },
                Ct)).Should().BeTrue();
        }

        if (HasTeam(held))
            await TeamReasonSeeds.GiveAsync(database, Now.UtcDateTime, tenant, site.Person, site.Caretaker, "Clinic");
        return site;
    }

    private static bool HasTeam(Held held) => held is Held.Team or Held.DirectAndTeam or Held.EndedDirectAndTeam;

    private Task<TenantMemberRecord?> PersonAsync(Site s) => Members(s.Tenant).FindMemberAsync(s.Tenant, s.Person, Ct);

    /// <summary>What every stored row says of the person's access, for a change that must leave it alone.</summary>
    private async Task<string> StateAsync(Site s)
    {
        if (await PersonAsync(s) is not { } member)
            return "none";

        static string Of(IEnumerable<TenantMemberRoleRecord> roles, IReadOnlyList<string>? permissions, bool limited, DateTime? end) =>
            $"{string.Join(',', roles.Select(r => r.Slug).Order())}+{string.Join(',', permissions ?? [])} limited={limited} end={end:O}";

        return string.Join(
            " | ",
            member.Reasons.Select(r => $"{r.Kind}: {Of(r.Roles, r.DirectPermissions, r.LimitTo24Hours, r.AccessEndsAt)}")
                .Prepend($"{member.Id}: {Of(member.Roles, member.DirectPermissions, member.LimitTo24Hours, member.AccessEndsAt)}"));
    }

    private async Task RowIsTheSumAsync(Site s)
    {
        var member = (await PersonAsync(s))!;
        await using var db = await Contexts(s.Tenant).CreateAsync(Ct);
        (await MembershipReasons.MatchesAsync(db, member.Id, Now.UtcDateTime, Ct)).Should().BeTrue("the row is the sum of its reasons");
    }

    private static IEnumerable<bool> TeamReasons(TenantMemberRecord? member) =>
        (member?.Reasons ?? []).Where(r => r.Kind == MembershipReasonKind.Team).Select(_ => true);

    private static Task<DirectJoin> JoinAsync(DirectMembership membership, Site s) => membership.JoinAsync(
        s.Tenant, s.Person,
        (_, _, _) => Task.FromResult(
            new NewTenantMember(s.Tenant, s.Person, [s.Viewer]) { How = MembershipJoinHow.Direct, By = null }),
        record: null, caller: null, Ct);

    private Task<ApproveAccessRequestResult> ApproveAsync(Site s) => Requests(s).ApproveAsync(
        s.Person, s.Tenant, [s.Viewer], null, limitTo24Hours: false, accessEndsAt: null, [Scope.FullAccess], s.Owner, caller: null, Ct);

    private static void ShouldBeOnlyTheNewAccess(TenantMemberRecord? member, Site s)
    {
        var direct = member!.DirectReason!;
        direct.Roles.Select(r => r.RoleId).Should().Equal(s.Viewer);
        direct.DirectPermissions.Should().BeNullOrEmpty();
        direct.LimitTo24Hours.Should().BeFalse();
        direct.AccessEndsAt.Should().BeNull();
    }

    [Fact]
    public async Task A_join_whose_commit_landed_without_an_answer_is_reported_as_joined()
    {
        var s = await SeedAsync("lost-answer", Held.Nothing);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var lossy = new SuppliedContextFactory(() => TestContexts.Context(
            database.AppConnectionString, s.Tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))));

        (await JoinAsync(TestDirectMembership.Build(lossy, new FakeTimeProvider(Now)), s)).Should().Be(DirectJoin.Joined);

        fault.Fired.Should().BeTrue();
        ShouldBeOnlyTheNewAccess(await PersonAsync(s), s);
    }

    [Theory]
    [InlineData(Held.Nothing, DirectJoin.Joined)]
    [InlineData(Held.Direct, DirectJoin.AlreadyMember)]
    [InlineData(Held.EndedDirect, DirectJoin.Joined)]
    [InlineData(Held.Team, DirectJoin.Joined)]
    [InlineData(Held.DirectAndTeam, DirectJoin.AlreadyMember)]
    [InlineData(Held.EndedDirectAndTeam, DirectJoin.Joined)]
    public async Task A_join_gives_only_the_new_access_unless_direct_access_is_in_force(Held held, DirectJoin expected)
    {
        var s = await SeedAsync("join", held);
        var before = await StateAsync(s);

        (await JoinAsync(Membership(s), s)).Should().Be(expected);

        if (expected == DirectJoin.AlreadyMember)
        {
            (await StateAsync(s)).Should().Be(before);
            return;
        }

        var member = await PersonAsync(s);
        ShouldBeOnlyTheNewAccess(member, s);
        TeamReasons(member).Should().HaveCount(HasTeam(held) ? 1 : 0);
        await RowIsTheSumAsync(s);
    }

    [Theory]
    [InlineData(Held.Nothing, true, false)]
    [InlineData(Held.Direct, true, false)]
    [InlineData(Held.EndedDirect, true, false)]
    [InlineData(Held.Team, false, true)]
    [InlineData(Held.DirectAndTeam, true, false)]
    [InlineData(Held.EndedDirectAndTeam, true, false)]
    public async Task A_removal_takes_the_direct_access_and_leaves_a_teams(Held held, bool ok, bool fromTeam)
    {
        var s = await SeedAsync("remove", held);
        var before = await StateAsync(s);

        var result = await Membership(s).RemoveAsync(s.Tenant, s.Person, allows: null, caller: null, Ct);

        (result.Ok, result.AccessFromTeam).Should().Be((ok, fromTeam));
        var member = await PersonAsync(s);
        if (fromTeam)
            (await StateAsync(s)).Should().Be(before);
        else if (!HasTeam(held))
            member.Should().BeNull();
        else
        {
            member!.DirectReason.Should().BeNull();
            TeamReasons(member).Should().ContainSingle();
            await RowIsTheSumAsync(s);
        }
    }

    [Theory]
    [InlineData(Held.Nothing, OwnerGuardedChange.NotFound)]
    [InlineData(Held.Direct, OwnerGuardedChange.Changed)]
    [InlineData(Held.EndedDirect, OwnerGuardedChange.Changed)]
    [InlineData(Held.Team, OwnerGuardedChange.FromTeam)]
    [InlineData(Held.DirectAndTeam, OwnerGuardedChange.Changed)]
    [InlineData(Held.EndedDirectAndTeam, OwnerGuardedChange.Changed)]
    public async Task An_end_date_is_set_on_the_direct_access_only(Held held, OwnerGuardedChange expected)
    {
        var s = await SeedAsync("end", held);
        var before = await StateAsync(s);
        var end = Now.UtcDateTime.AddDays(5);

        (await Membership(s).SetAccessEndAsync(s.Tenant, await MemberIdAsync(s), end, Now.UtcDateTime, allows: null, Ct)).Should().Be(expected);

        if (expected != OwnerGuardedChange.Changed)
        {
            (await StateAsync(s)).Should().Be(before);
            return;
        }

        var member = (await PersonAsync(s))!;
        member.DirectReason!.AccessEndsAt.Should().Be(end);
        TeamReasons(member).Should().HaveCount(HasTeam(held) ? 1 : 0);
        await RowIsTheSumAsync(s);
    }

    [Theory]
    [InlineData(Held.Nothing, OwnerGuardedChange.NotFound)]
    [InlineData(Held.Direct, OwnerGuardedChange.Changed)]
    [InlineData(Held.EndedDirect, OwnerGuardedChange.Changed)]
    [InlineData(Held.Team, OwnerGuardedChange.FromTeam)]
    [InlineData(Held.DirectAndTeam, OwnerGuardedChange.Changed)]
    [InlineData(Held.EndedDirectAndTeam, OwnerGuardedChange.Changed)]
    public async Task Roles_are_replaced_on_the_direct_access_only(Held held, OwnerGuardedChange expected)
    {
        var s = await SeedAsync("roles", held);
        var before = await StateAsync(s);

        (await Membership(s).ReplaceRolesAsync(s.Tenant, await MemberIdAsync(s), [s.Caretaker], [s.Viewer], allows: null, Ct)).Should().Be(expected);

        if (expected != OwnerGuardedChange.Changed)
        {
            (await StateAsync(s)).Should().Be(before);
            return;
        }

        var member = (await PersonAsync(s))!;
        member.DirectReason!.Roles.Select(r => r.RoleId).Should().Equal(s.Viewer);
        TeamReasons(member).Should().HaveCount(HasTeam(held) ? 1 : 0);
        await RowIsTheSumAsync(s);
    }

    [Theory]
    [InlineData(Held.Direct)]
    [InlineData(Held.EndedDirect)]
    [InlineData(Held.DirectAndTeam)]
    [InlineData(Held.EndedDirectAndTeam)]
    public async Task Every_part_of_one_change_is_made_on_the_direct_access_only(Held held)
    {
        var s = await SeedAsync("every-part", held);
        var end = Now.UtcDateTime.AddDays(5);

        (await Membership(s).ChangeAsync(
            s.Tenant, await MemberIdAsync(s),
            new MemberChange
            {
                RemovedRoleIds = [s.Caretaker],
                AddedRoleIds = [s.Viewer],
                DirectPermissions = new MemberPermissionsChange([Scope.ReportsRead], [Scope.GlucoseRead]),
                LimitTo24Hours = false,
                AccessEnd = new MemberAccessEnd(end),
            },
            at: null, allows: null, caller: null, Ct)).Should().Be(OwnerGuardedChange.Changed);

        var member = (await PersonAsync(s))!;
        var direct = member.DirectReason!;
        direct.Roles.Select(r => r.RoleId).Should().Equal(s.Viewer);
        direct.DirectPermissions.Should().Equal(Scope.GlucoseRead);
        direct.LimitTo24Hours.Should().BeFalse();
        direct.AccessEndsAt.Should().Be(end);
        TeamReasons(member).Should().HaveCount(HasTeam(held) ? 1 : 0);
        await RowIsTheSumAsync(s);
    }

    private async Task<Guid> MemberIdAsync(Site s) => (await PersonAsync(s))?.Id ?? Guid.CreateVersion7();

    [Fact]
    public async Task Adding_a_member_restores_one_whose_access_has_ended_and_refuses_one_whose_access_has_not()
    {
        var s = await SeedAsync("platform-add", Held.EndedDirect);

        (await Tenants(s).AddMemberAsync(s.Tenant, s.Person, [s.Viewer], caller: null)).Should().BeTrue();
        ShouldBeOnlyTheNewAccess(await PersonAsync(s), s);

        (await Tenants(s).AddMemberAsync(s.Tenant, s.Person, [s.Viewer], caller: null)).Should().BeFalse();
    }

    [Theory]
    [InlineData(Held.EndedDirect)]
    [InlineData(Held.EndedDirectAndTeam)]
    public async Task An_approved_access_request_restores_a_person_whose_access_has_ended(Held held)
    {
        var s = await SeedAsync("approve-ended", held, pending: true);

        (await ApproveAsync(s)).Outcome.Should().Be(ApproveAccessRequestOutcome.Approved);

        var member = await PersonAsync(s);
        ShouldBeOnlyTheNewAccess(member, s);
        TeamReasons(member).Should().HaveCount(HasTeam(held) ? 1 : 0);
        await RowIsTheSumAsync(s);
        (await Subjects(s.Tenant).GetAsync(s.Person, Ct))!.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task An_access_request_of_a_person_with_direct_access_in_force_is_refused_and_stays_pending()
    {
        var s = await SeedAsync("approve-member", Held.Direct, pending: true);
        var before = await StateAsync(s);

        (await ApproveAsync(s)).Outcome.Should().Be(ApproveAccessRequestOutcome.AlreadyMember);

        (await StateAsync(s)).Should().Be(before);
        (await Subjects(s.Tenant).GetAsync(s.Person, Ct))!.ApprovalStatus.Should().Be(nameof(ApprovalStatus.Pending));
    }

    [Theory]
    [InlineData(Change.Remove)]
    [InlineData(Change.End)]
    [InlineData(Change.Roles)]
    public async Task A_change_the_caller_may_not_make_leaves_everything_as_it_was(Change change)
    {
        var s = await SeedAsync("refused", Held.DirectAndTeam);
        var before = await StateAsync(s);

        (await RunAsync(change, Membership(s), s, await MemberIdAsync(s), _ => false)).Should().BeFalse();

        (await StateAsync(s)).Should().Be(before);
    }

    /// <summary>Runs <paramref name="change"/> on the person and says whether it was made.</summary>
    private static async Task<bool> RunAsync(
        Change change, DirectMembership membership, Site s, Guid memberId, Func<TenantMemberRecord, bool>? allows) => change switch
        {
            Change.Join => await JoinAsync(membership, s) == DirectJoin.Joined,
            Change.Remove => (await membership.RemoveAsync(s.Tenant, s.Person, allows, caller: null, Ct)).Ok,
            Change.End => await membership.SetAccessEndAsync(s.Tenant, memberId, Now.UtcDateTime.AddDays(5), Now.UtcDateTime, allows, Ct)
                == OwnerGuardedChange.Changed,
            Change.Roles => await membership.ReplaceRolesAsync(s.Tenant, memberId, [s.Caretaker], [s.Viewer], allows, Ct)
                == OwnerGuardedChange.Changed,
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };

    /// <summary>
    /// Holds the person's membership lock while each of <paramref name="changes"/> queues behind the one before it,
    /// then lets them run in that order. Whatever a change read before it queued is out of date once it runs.
    /// </summary>
    private async Task QueueAsync(Site s, params Func<Task>[] changes)
    {
        await using var holder = TestContexts.Context(database.AppConnectionString, s.Tenant);
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await holder.LockMembershipAsync(s.Tenant, s.Person, Ct);

        var running = new List<Task>();
        foreach (var change in changes)
        {
            running.Add(change());
            await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, running.Count, [.. running]);
        }

        await held.RollbackAsync(Ct);
        await Task.WhenAll(running).WaitAsync(Eventually.DefaultPatience);
    }

    private static Func<Task> Keep<T>(Func<Task<T>> change, List<T> results) => async () =>
    {
        var result = await change();
        lock (results)
            results.Add(result);
    };

    [Theory]
    [InlineData(Held.Nothing)]
    [InlineData(Held.EndedDirect)]
    [InlineData(Held.Team)]
    public async Task Two_joins_at_once_give_one_direct_access(Held held)
    {
        var s = await SeedAsync("two-joins", held);
        var joins = new List<DirectJoin>();

        await QueueAsync(s, Keep(() => JoinAsync(Membership(s), s), joins), Keep(() => JoinAsync(Membership(s), s), joins));

        joins.Should().BeEquivalentTo([DirectJoin.Joined, DirectJoin.AlreadyMember]);
        ShouldBeOnlyTheNewAccess(await PersonAsync(s), s);
        await RowIsTheSumAsync(s);
    }

    [Fact]
    public async Task A_removal_behind_a_join_takes_the_access_the_join_gave()
    {
        var s = await SeedAsync("join-remove", Held.EndedDirect);

        await QueueAsync(s,
            async () => (await JoinAsync(Membership(s), s)).Should().Be(DirectJoin.Joined),
            async () => (await Membership(s).RemoveAsync(s.Tenant, s.Person, allows: null, caller: null, Ct)).Ok.Should().BeTrue());

        (await PersonAsync(s)).Should().BeNull("a removal that answers success leaves the person no direct access");
    }

    [Fact]
    public async Task A_join_behind_a_removal_gives_only_the_new_access()
    {
        var s = await SeedAsync("remove-join", Held.Direct);

        await QueueAsync(s,
            async () => (await Membership(s).RemoveAsync(s.Tenant, s.Person, allows: null, caller: null, Ct)).Ok.Should().BeTrue(),
            async () => (await JoinAsync(Membership(s), s)).Should().Be(DirectJoin.Joined));

        ShouldBeOnlyTheNewAccess(await PersonAsync(s), s);
    }

    [Fact]
    public async Task A_removal_takes_the_access_of_a_person_who_was_removed_and_let_in_again_while_it_waited()
    {
        var s = await SeedAsync("remove-rejoin", Held.Direct);

        await QueueAsync(s,
            async () => (await Membership(s).RemoveAsync(s.Tenant, s.Person, allows: null, caller: null, Ct)).Ok.Should().BeTrue(),
            async () => (await JoinAsync(Membership(s), s)).Should().Be(DirectJoin.Joined),
            async () => (await Membership(s).RemoveAsync(s.Tenant, s.Person, allows: null, caller: null, Ct)).Ok.Should().BeTrue());

        (await PersonAsync(s)).Should().BeNull("a removal that answers success leaves the person no direct access");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_stops_what_the_person_made_by_the_end_date_their_access_has_when_it_runs(bool endSetInTheGap)
    {
        var s = await SeedAsync("remove-end", Held.Direct);
        var memberId = await MemberIdAsync(s);
        var device = await Subjects(s.Tenant).EnsureDeviceSubjectAsync(Ct);
        var credential = await new OAuthGrantRepository(Contexts(s.Tenant)).CreateAsync(
            new NewOAuthGrant(
                null, device, OAuthGrantTypes.Direct, [Scope.GlucoseRead], "uploader", Guid.NewGuid().ToString("N"), null, null, false,
                CreatedBySubjectId: s.Person),
            Ct);
        Func<Task> removal = async () => (await Membership(s).RemoveAsync(s.Tenant, s.Person, allows: null, caller: null, Ct)).Ok.Should().BeTrue();

        if (endSetInTheGap)
        {
            await QueueAsync(s,
                async () => (await Membership(s).SetAccessEndAsync(
                    s.Tenant, memberId, Now.UtcDateTime.AddDays(5), Now.UtcDateTime, allows: null, Ct)).Should().Be(OwnerGuardedChange.Changed),
                removal);
        }
        else
        {
            await removal();
        }

        (await PersonAsync(s)).Should().BeNull();
        await using var db = await Contexts(s.Tenant).CreateAsync(Ct);
        (await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == credential, Ct)).ExpiresAt
            .Should().Be(endSetInTheGap ? Now.UtcDateTime : null, "what a person with an end date made stops with their access");
    }

    [Theory]
    [InlineData(Change.Remove)]
    [InlineData(Change.End)]
    [InlineData(Change.Roles)]
    public async Task A_change_is_judged_on_the_access_the_person_was_given_while_it_waited(Change change)
    {
        var s = await SeedAsync("judged", Held.Direct);
        var memberId = await MemberIdAsync(s);
        Func<TenantMemberRecord, bool> below = member => !member.Holds(Scope.TenantSettings);
        below((await PersonAsync(s))!).Should().BeTrue("the caller may change the person as they are read");
        bool? made = null;

        await QueueAsync(s,
            async () => (await Membership(s).ReplaceRolesAsync(s.Tenant, memberId, [], [s.Admin], allows: null, Ct))
                .Should().Be(OwnerGuardedChange.Changed),
            async () => made = await RunAsync(change, Membership(s), s, memberId, below));

        made.Should().BeFalse();
        var direct = (await PersonAsync(s))!.DirectReason!;
        direct.Roles.Select(r => r.RoleId).Should().BeEquivalentTo([s.Caretaker, s.Admin]);
        direct.AccessEndsAt.Should().BeNull();
    }

    [Fact]
    public async Task Two_approvals_at_once_give_one_membership_and_one_refusal()
    {
        var s = await SeedAsync("two-approvals", Held.Nothing, pending: true);
        var approvals = new List<ApproveAccessRequestOutcome>();

        await QueueAsync(s,
            Keep(async () => (await ApproveAsync(s)).Outcome, approvals),
            Keep(async () => (await ApproveAsync(s)).Outcome, approvals));

        approvals.Should().BeEquivalentTo([ApproveAccessRequestOutcome.Approved, ApproveAccessRequestOutcome.AlreadyMember]);
        ShouldBeOnlyTheNewAccess(await PersonAsync(s), s);
    }

    [Fact]
    public async Task An_approval_that_waited_while_the_person_was_approved_and_removed_does_not_let_them_in_again()
    {
        var s = await SeedAsync("stale-approval", Held.Nothing, pending: true);

        await QueueAsync(s,
            async () => (await ApproveAsync(s)).Outcome.Should().Be(ApproveAccessRequestOutcome.Approved),
            async () => (await Membership(s).RemoveAsync(s.Tenant, s.Person, allows: null, caller: null, Ct)).Ok.Should().BeTrue(),
            async () => (await ApproveAsync(s)).Outcome.Should().Be(ApproveAccessRequestOutcome.NotFound));

        (await PersonAsync(s)).Should().BeNull();
    }

    [Fact]
    public async Task A_join_behind_the_deletion_of_the_account_lets_no_one_in()
    {
        var s = await SeedAsync("join-deleted", Held.EndedDirect);

        await QueueAsync(s,
            async () => (await SubjectDeletions.DeleteAsync(Contexts(s.Tenant), AccountLinkRoutes.Off, s.Person, Ct))
                .Should().BeOfType<SubjectChange.Changed>(),
            async () => (await JoinAsync(Membership(s), s)).Should().Be(DirectJoin.SubjectGone));

        (await PersonAsync(s)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Adding_an_account_that_does_not_exist_is_refused_as_another_servers_whatever_the_role(bool runsTheSite)
    {
        var s = await SeedAsync("no-account", Held.Nothing);

        await FluentActions.Awaiting(() => Tenants(s).AddMemberAsync(
                s.Tenant, Guid.CreateVersion7(), [runsTheSite ? s.Admin : s.Viewer], caller: null))
            .Should().ThrowAsync<RemoteAccountAccessException>();
    }

    [Theory]
    [InlineData(Change.Join)]
    [InlineData(Change.Remove)]
    [InlineData(Change.End)]
    [InlineData(Change.Roles)]
    public async Task A_stored_change_is_answered_as_made_when_the_recount_after_it_fails(Change change)
    {
        var s = await SeedAsync("recount", change == Change.Join ? Held.EndedDirect : Held.Direct);
        var before = await StateAsync(s);
        var teams = new Mock<ITeamRepository>();
        var announcer = InertTeamStaff.Announcer(teams);
        teams.Setup(t => t.ListAccessOfTenantAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("the store is unavailable"));

        (await RunAsync(change, Membership(s, announcer), s, await MemberIdAsync(s), allows: null)).Should().BeTrue();

        teams.Verify(t => t.ListAccessOfTenantAsync(s.Tenant, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        (await StateAsync(s)).Should().NotBe(before);
    }
}
