using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Demo;
using Nocturne.API.Tests.Reports;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Tests.Services.Demo;

/// <summary>
/// The goals each person of the demo clinic is seeded with (<see cref="DemoClinicSeeds.Goals"/>), and the state each is
/// left in. Whether the person's data meets each goal is pinned on the simulated data by <c>DemoArchetypeTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public class DemoClinicGoalSeedsTests
{
    private static readonly Guid Owner = Guid.CreateVersion7();
    private static readonly Guid Persona = Guid.CreateVersion7();
    private static readonly DateTime Now = new(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 11, 28);

    public static TheoryData<string> SeededPeople() => [.. DemoClinicSeeds.Goals.Keys];

    [Theory]
    [MemberData(nameof(SeededPeople))]
    public void Each_seeded_goal_is_one_the_engine_checks(string key)
    {
        var catalogue = new GoalCatalogue(ReportSpecValidatorTests.Registry, RecordDatasetTests.Validator);

        foreach (var goal in DemoClinicSeeds.Goals[key])
            catalogue.Check("glucose_statistics", goal.Field, goal.Days, goal.Comparison, goal.Value).Should().BeEmpty($"{key} {goal.Field}");
    }

    [Fact]
    public void Every_seeded_person_is_a_person_of_the_clinic_and_two_have_no_goal()
    {
        DemoClinicSeeds.Goals.Keys.Should().BeSubsetOf(DemoClinic.People.Select(p => p.Key));
        DemoClinic.People.Select(p => p.Key).Except(DemoClinicSeeds.Goals.Keys).Should().BeEquivalentTo("maddie", "gus");
    }

    [Fact]
    public async Task Sam_has_two_consensus_goals_the_clinic_proposed_and_the_owner_accepted()
    {
        var goals = await SeedAsync("sam");

        goals.Select(g => (g.Field, g.Days, g.Comparison, g.Value)).Should().Equal(
            ("timeInRangePercent", 14, GoalComparison.AtLeast, 70.0),
            ("cv", 14, GoalComparison.AtMost, 36.0));
        goals.Should().OnlyContain(g => g.State == GoalState.Active && g.ProposedBy == Persona && g.AgreedBy == Owner
            && g.AgreedAt == Now.AddDays(-20) && g.Events[0].At == Now.AddDays(-21) && g.ReachedAt == null && g.DueOn == null);
    }

    [Fact]
    public async Task Tom_has_an_active_goal_due_in_three_weeks()
    {
        var goal = (await SeedAsync("tom")).Single();

        (goal.Field, goal.Comparison, goal.Value, goal.State, goal.AgreedBy).Should().Be(
            ("timeInRangePercent", GoalComparison.AtLeast, 50.0, GoalState.Active, (Guid?)Owner));
        goal.DueOn.Should().Be(Today.AddDays(21));
    }

    [Fact]
    public async Task Lena_has_an_active_goal_whose_due_date_has_passed()
    {
        var goal = (await SeedAsync("lena")).Single();

        (goal.Field, goal.Days, goal.Comparison, goal.Value, goal.State).Should().Be(
            ("timeBelow", 14, GoalComparison.AtMost, 1.0, GoalState.Active));
        goal.DueOn.Should().Be(Today.AddDays(-7));
        GoalViews.IsOverdue(goal, Today).Should().BeTrue();
    }

    [Fact]
    public async Task Liam_has_a_reached_step_replaced_by_an_active_next_step()
    {
        var goals = await SeedAsync("liam");

        goals.Should().HaveCount(2);
        var (first, next) = (goals[0], goals[1]);
        (first.Value, first.State, first.ReachedAt, first.EndedAt).Should().Be(
            (55.0, GoalState.Reached, (DateTime?)Now.AddDays(-14), (DateTime?)Now.AddDays(-10)));
        (next.Value, next.State, next.PreviousGoalId, next.ReachedAt).Should().Be((70.0, GoalState.Active, (Guid?)first.Id, (DateTime?)null));
        next.Field.Should().Be(first.Field);
    }

    [Fact]
    public async Task Rory_has_a_proposal_from_the_clinic_waiting_for_the_owner()
    {
        var goal = (await SeedAsync("rory")).Single();

        (goal.Field, goal.Comparison, goal.Value, goal.State, goal.ProposedBy, goal.AgreedBy).Should().Be(
            ("timeAbove", GoalComparison.AtMost, 25.0, GoalState.Proposed, (Guid?)Persona, (Guid?)null));
    }

    [Theory]
    [InlineData("paula", "timeBelow", 14, 4.0)]
    [InlineData("katie", "sensorWornPercent", 1, 95.0)]
    [InlineData("john", "timeInRangePercent", 14, 70.0)]
    public async Task The_other_people_have_one_goal_the_owner_set(string key, string field, int days, double value)
    {
        var goal = (await SeedAsync(key)).Single();

        (goal.Field, goal.Days, goal.Value, goal.State, goal.ProposedBy, goal.AgreedBy).Should().Be(
            (field, days, value, GoalState.Active, (Guid?)Owner, (Guid?)Owner));
        goal.Events.Select(e => (e.Kind, e.SubjectId)).Should().Equal((GoalEventKind.Set, (Guid?)Owner));
    }

    [Theory]
    [InlineData("maddie")]
    [InlineData("gus")]
    [InlineData("nobody")]
    public async Task A_person_with_no_row_gets_no_goal(string key)
    {
        var store = new InMemoryGoals();
        var site = Guid.CreateVersion7();

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), key, Owner, Persona, Now, CancellationToken.None)).Should().BeFalse();

        store.Sites.GetValueOrDefault(site).Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_site_that_holds_a_goal_gets_nothing_more()
    {
        var store = new InMemoryGoals();
        var site = Guid.CreateVersion7();
        await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "mean", 14, GoalComparison.AtMost, 150, null, null), Owner, true, Now, CancellationToken.None);

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "sam", Owner, Persona, Now, CancellationToken.None)).Should().BeFalse();

        store.Sites[site].Select(g => g.Field).Should().Equal("mean");
    }

    [Fact]
    public async Task A_refused_write_stops_the_seed()
    {
        var goals = new Mock<IGoalRepository>();
        goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Goal>());
        goals.Setup(g => g.CreateAsync(It.IsAny<GoalDraft>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoalWrite.Refused(GoalChange.ActiveForFact));

        var seed = () => DemoClinicSeeds.SeedGoalsAsync(goals.Object, "tom", Owner, Persona, Now, CancellationToken.None);

        await seed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ActiveForFact*");
    }

    private static async Task<IReadOnlyList<Goal>> SeedAsync(string key)
    {
        var store = new InMemoryGoals();
        var site = Guid.CreateVersion7();
        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), key, Owner, Persona, Now, CancellationToken.None)).Should().BeTrue();
        return store.Sites[site];
    }
}
