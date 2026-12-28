using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Models.Goals;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A person's goals against real Postgres under RLS: who sets and who proposes, one active goal per fact, a next step
/// replacing its predecessor (reached when it was reached, else retired, with one replaced event either way), reached
/// recorded once, and tenant isolation.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class GoalRepositoryTests
{
    private const string Statistics = "glucose_statistics";
    private const string TimeInRange = "timeInRangePercent";

    private static readonly DateTime Now = new(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc);

    private readonly RlsCompletenessFixture _fx;

    public GoalRepositoryTests(RlsCompletenessFixture fx) => _fx = fx;

    [Fact]
    public async Task An_owner_sets_a_goal_in_force_and_a_member_proposes_one_that_waits()
    {
        var (tenant, owner, member) = await SeedAsync();
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, tenant);

        var set = await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None);
        var proposed = await goals.CreateAsync(Draft("cv", 36), member, byOwner: false, Now, CancellationToken.None);

        set.Change.Should().Be(GoalChange.Changed);
        set.Goal!.State.Should().Be(GoalState.Active);
        set.Goal.AgreedBy.Should().Be(owner);
        set.Goal.AgreedAt.Should().Be(Now);
        set.Goal.Events.Should().ContainSingle().Which.Should().Be(new GoalEvent(GoalEventKind.Set, owner, "Owner", Now));

        proposed.Goal!.State.Should().Be(GoalState.Proposed);
        proposed.Goal.ProposedBy.Should().Be(member);
        proposed.Goal.AgreedAt.Should().BeNull();
        proposed.Goal.Events.Single().Kind.Should().Be(GoalEventKind.Proposed);

        var accepted = await goals.AcceptAsync(proposed.Goal.Id, owner, Now.AddHours(1), CancellationToken.None);

        accepted.Goal!.State.Should().Be(GoalState.Active);
        accepted.Goal.AgreedBy.Should().Be(owner);
        accepted.Goal.Events.Select(e => e.Kind).Should().Equal(GoalEventKind.Proposed, GoalEventKind.Agreed);
        (await goals.GetAllAsync(CancellationToken.None)).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_fact_with_an_active_goal_refuses_a_plain_set_proposal_or_acceptance()
    {
        var (tenant, owner, member) = await SeedAsync();
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, tenant);

        var waiting = await goals.CreateAsync(Draft(TimeInRange, 60), member, byOwner: false, Now, CancellationToken.None);
        await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None);

        (await goals.CreateAsync(Draft(TimeInRange, 75), owner, byOwner: true, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.ActiveForFact);
        (await goals.CreateAsync(Draft(TimeInRange, 75), member, byOwner: false, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.ActiveForFact);
        (await goals.AcceptAsync(waiting.Goal!.Id, owner, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.ActiveForFact);
    }

    [Fact]
    public async Task A_next_step_must_follow_an_active_goal_on_the_same_fact()
    {
        var (tenant, owner, member) = await SeedAsync();
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, tenant);

        var first = (await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None)).Goal!;

        (await goals.CreateAsync(Draft("cv", 36, first.Id), member, byOwner: false, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.OtherFact);
        (await goals.CreateAsync(Draft(TimeInRange, 75, Guid.NewGuid()), member, byOwner: false, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.NotFound);

        var proposal = (await goals.CreateAsync(Draft("cv", 36), member, byOwner: false, Now, CancellationToken.None)).Goal!;
        (await goals.CreateAsync(Draft("cv", 33, proposal.Id), owner, byOwner: true, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.PredecessorProposed);

        await goals.RetireAsync(first.Id, owner, Now, CancellationToken.None);

        (await goals.CreateAsync(Draft(TimeInRange, 75, first.Id), member, byOwner: false, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.PredecessorReplaced);
    }

    [Fact]
    public async Task Of_several_waiting_next_steps_the_first_accepted_retires_an_unreached_predecessor_and_the_rest_are_refused()
    {
        var (tenant, owner, member) = await SeedAsync();
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, tenant);

        var first = (await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None)).Goal!;
        var stepA = (await goals.CreateAsync(Draft(TimeInRange, 72, first.Id), member, byOwner: false, Now, CancellationToken.None)).Goal!;
        var stepB = (await goals.CreateAsync(Draft(TimeInRange, 75, first.Id), member, byOwner: false, Now, CancellationToken.None)).Goal!;
        stepA.State.Should().Be(GoalState.Proposed);
        stepB.State.Should().Be(GoalState.Proposed);

        var accepted = await goals.AcceptAsync(stepA.Id, owner, Now.AddDays(1), CancellationToken.None);
        accepted.Goal!.State.Should().Be(GoalState.Active);

        (await goals.AcceptAsync(stepB.Id, owner, Now.AddDays(1), CancellationToken.None))
            .Change.Should().Be(GoalChange.PredecessorReplaced);

        var all = await goals.GetAllAsync(CancellationToken.None);
        var predecessor = all.Single(g => g.Id == first.Id);
        predecessor.State.Should().Be(GoalState.Retired);
        predecessor.EndedAt.Should().Be(Now.AddDays(1));
        predecessor.ReachedAt.Should().BeNull();
        predecessor.Events.Should().Equal(
            new GoalEvent(GoalEventKind.Set, owner, "Owner", Now),
            new GoalEvent(GoalEventKind.Replaced, owner, "Owner", Now.AddDays(1)));
        all.Single(g => g.Id == stepB.Id).State.Should().Be(GoalState.Proposed);
        all.Count(g => g.State == GoalState.Active).Should().Be(1);
    }

    [Fact]
    public async Task Reached_is_recorded_once_the_goal_stays_active_and_an_owners_next_step_moves_it_to_reached()
    {
        var (tenant, owner, _) = await SeedAsync();
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, tenant);

        var first = (await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None)).Goal!;

        (await goals.RecordReachedAsync(first.Id, Now.AddDays(14), CancellationToken.None)).Should().BeTrue();
        (await goals.RecordReachedAsync(first.Id, Now.AddDays(15), CancellationToken.None)).Should().BeFalse();

        var reached = (await goals.GetAllAsync(CancellationToken.None)).Single();
        reached.State.Should().Be(GoalState.Active);
        reached.ReachedAt.Should().Be(Now.AddDays(14));
        reached.Events.Should().ContainSingle(e => e.Kind == GoalEventKind.Reached)
            .Which.SubjectId.Should().BeNull();

        var next = await goals.CreateAsync(Draft(TimeInRange, 75, first.Id), owner, byOwner: true, Now.AddDays(16), CancellationToken.None);
        next.Goal!.State.Should().Be(GoalState.Active);
        next.Goal.PreviousGoalId.Should().Be(first.Id);

        var predecessor = (await goals.GetAllAsync(CancellationToken.None)).Single(g => g.Id == first.Id);
        predecessor.State.Should().Be(GoalState.Reached);
        predecessor.EndedAt.Should().Be(Now.AddDays(16));
        predecessor.Events.Select(e => e.Kind).Should().Equal(GoalEventKind.Set, GoalEventKind.Reached, GoalEventKind.Replaced);
        predecessor.Events.Last().Should().Be(new GoalEvent(GoalEventKind.Replaced, owner, "Owner", Now.AddDays(16)));
        (await goals.RecordReachedAsync(first.Id, Now.AddDays(17), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task An_owner_declines_a_proposal_and_retires_an_active_goal_once()
    {
        var (tenant, owner, member) = await SeedAsync();
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, tenant);

        var proposed = (await goals.CreateAsync(Draft("cv", 36), member, byOwner: false, Now, CancellationToken.None)).Goal!;
        var active = (await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None)).Goal!;

        (await goals.RetireAsync(proposed.Id, owner, Now, CancellationToken.None)).Change.Should().Be(GoalChange.WrongState);
        (await goals.DeclineAsync(active.Id, owner, Now, CancellationToken.None)).Change.Should().Be(GoalChange.WrongState);

        var declined = await goals.DeclineAsync(proposed.Id, owner, Now.AddHours(1), CancellationToken.None);
        declined.Goal!.State.Should().Be(GoalState.Declined);
        declined.Goal.EndedAt.Should().Be(Now.AddHours(1));
        declined.Goal.Events.Last().Should().Be(new GoalEvent(GoalEventKind.Declined, owner, "Owner", Now.AddHours(1)));

        var retired = await goals.RetireAsync(active.Id, owner, Now.AddHours(2), CancellationToken.None);
        retired.Goal!.State.Should().Be(GoalState.Retired);
        retired.Goal.Events.Last().Kind.Should().Be(GoalEventKind.Retired);

        (await goals.AcceptAsync(proposed.Id, owner, Now, CancellationToken.None)).Change.Should().Be(GoalChange.WrongState);
        (await goals.RetireAsync(active.Id, owner, Now, CancellationToken.None)).Change.Should().Be(GoalChange.WrongState);
        (await goals.RetireAsync(Guid.NewGuid(), owner, Now, CancellationToken.None)).Change.Should().Be(GoalChange.NotFound);
        (await goals.RecordReachedAsync(active.Id, Now, CancellationToken.None)).Should().BeFalse();

        (await goals.CreateAsync(Draft(TimeInRange, 72), owner, byOwner: true, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.Changed, "a retired goal no longer holds its fact");
    }

    [Fact]
    public async Task One_goal_is_read_with_its_record_and_an_unknown_one_is_null()
    {
        var (tenant, owner, member) = await SeedAsync();
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, tenant);

        var proposed = (await goals.CreateAsync(Draft("cv", 36), member, byOwner: false, Now, CancellationToken.None)).Goal!;
        await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None);

        (await goals.GetAsync(proposed.Id, CancellationToken.None)).Should().BeEquivalentTo(proposed);
        (await goals.GetAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_tenant_never_reads_or_changes_another_tenants_goals()
    {
        var (mine, owner, _) = await SeedAsync();
        var (theirs, theirOwner, _) = await SeedAsync();
        await using var provider = BuildProvider();

        await using var theirScope = provider.CreateAsyncScope();
        var theirGoals = NewRepository(theirScope.ServiceProvider, theirs);
        var theirGoal = (await theirGoals.CreateAsync(Draft(TimeInRange, 70), theirOwner, byOwner: true, Now, CancellationToken.None)).Goal!;

        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, mine);

        (await goals.GetAllAsync(CancellationToken.None)).Should().BeEmpty();
        (await goals.GetAsync(theirGoal.Id, CancellationToken.None)).Should().BeNull();
        (await goals.RetireAsync(theirGoal.Id, owner, Now, CancellationToken.None)).Change.Should().Be(GoalChange.NotFound);
        (await goals.RecordReachedAsync(theirGoal.Id, Now, CancellationToken.None)).Should().BeFalse();
        (await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.Changed, "the one-active-goal rule is per tenant");

        (await theirGoals.GetAllAsync(CancellationToken.None)).Should().ContainSingle()
            .Which.State.Should().Be(GoalState.Active);
    }

    [Fact]
    public async Task Only_proposals_of_the_tenant_are_removed_and_a_removed_one_is_read_no_more()
    {
        var (mine, owner, member) = await SeedAsync();
        var (theirs, _, theirMember) = await SeedAsync();
        await using var provider = BuildProvider();

        await using var theirScope = provider.CreateAsyncScope();
        var theirGoals = NewRepository(theirScope.ServiceProvider, theirs);
        var theirProposal = (await theirGoals.CreateAsync(Draft("cv", 36), theirMember, byOwner: false, Now, CancellationToken.None)).Goal!;

        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, mine);
        var proposal = (await goals.CreateAsync(Draft("cv", 36), member, byOwner: false, Now, CancellationToken.None)).Goal!;
        var active = (await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None)).Goal!;

        (await goals.RemoveProposalsAsync([proposal.Id, active.Id, theirProposal.Id], Now.AddHours(1), CancellationToken.None))
            .Should().Be(1);
        (await goals.RemoveProposalsAsync([], Now, CancellationToken.None)).Should().Be(0);

        (await goals.GetAllAsync(CancellationToken.None)).Select(g => g.Id).Should().Equal(active.Id);
        (await goals.GetAsync(proposal.Id, CancellationToken.None)).Should().BeNull();
        (await goals.AcceptAsync(proposal.Id, owner, Now, CancellationToken.None)).Change.Should().Be(GoalChange.NotFound);
        (await theirGoals.GetAllAsync(CancellationToken.None)).Select(g => g.Id).Should().Equal(theirProposal.Id);
    }

    [Fact]
    public async Task A_member_has_a_bounded_number_of_open_proposals_and_an_owners_answer_makes_room()
    {
        var (tenant, owner, member) = await SeedAsync();
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var goals = NewRepository(scope.ServiceProvider, tenant);
        Task<GoalWrite> ProposeAsync() => goals.CreateAsync(Draft("cv", 36), member, byOwner: false, Now, CancellationToken.None);

        var proposals = new List<GoalWrite>();
        for (var i = 0; i < GoalLimits.MaxOpenProposals; i++)
            proposals.Add(await ProposeAsync());

        proposals.Should().OnlyContain(p => p.Change == GoalChange.Changed);
        (await ProposeAsync()).Change.Should().Be(GoalChange.TooManyProposals);
        (await goals.CreateAsync(Draft(TimeInRange, 70), owner, byOwner: true, Now, CancellationToken.None))
            .Change.Should().Be(GoalChange.Changed);

        await goals.DeclineAsync(proposals[0].Goal!.Id, owner, Now, CancellationToken.None);

        (await ProposeAsync()).Change.Should().Be(GoalChange.Changed);
    }

    // ---- helpers ----

    private static GoalDraft Draft(string field, double value, Guid? previous = null) =>
        new(Statistics, field, 14, GoalComparison.AtLeast, value, null, previous);

    private ServiceProvider BuildProvider() => TenantReaderData.BuildProvider(_fx.AppConnectionString);

    private static GoalRepository NewRepository(IServiceProvider scope, Guid tenant)
    {
        TenantReaderData.Resolve(scope, tenant);
        return new GoalRepository(scope.GetRequiredService<INocturneDbContextFactory>());
    }

    /// <summary>A tenant and two subjects, named Owner and Member, to stamp the goals' events.</summary>
    private async Task<(Guid Tenant, Guid Owner, Guid Member)> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        var owner = Guid.CreateVersion7();
        var member = Guid.CreateVersion7();
        await using var conn = await _fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"goals-{tenant:N}", "goal-repo-test");
        await conn.ExecuteAsync(
            """
            INSERT INTO subjects (id, name, username, is_active, is_system_subject, created_at, updated_at, approval_status)
            VALUES (@owner, 'Owner', @ownerName, true, false, now(), now(), 'Approved'),
                   (@member, 'Member', @memberName, true, false, now(), now(), 'Approved');
            """,
            ("owner", owner), ("ownerName", $"owner-{owner:N}"), ("member", member), ("memberName", $"member-{member:N}"));
        return (tenant, owner, member);
    }
}
