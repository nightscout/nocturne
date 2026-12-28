using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Demo;
using Nocturne.API.Tests.Reports;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Goals;
using Nocturne.Tests.Shared.Logging;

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
    private static readonly ILogger Log = NullLogger.Instance;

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
    [InlineData("katie", "mean", 1, 80.0)]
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
        var store = Store();
        var site = Guid.CreateVersion7();

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), key, Owner, Persona, Now, Log, CancellationToken.None)).Should().BeFalse();

        store.Sites.GetValueOrDefault(site).Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_second_seed_writes_nothing()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "liam", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();
        var first = store.Sites[site].ToList();

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "liam", Owner, Persona, Now.AddHours(3), Log, CancellationToken.None))
            .Should().BeFalse();

        store.Sites[site].Should().Equal(first);
    }

    [Fact]
    public async Task A_goal_that_is_no_row_of_the_seed_is_left_and_the_seed_is_written_beside_it()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var visitors = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "mean", 14, GoalComparison.AtMost, 150, null, null), Persona, false, Now, CancellationToken.None));

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "sam", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        store.Sites[site].Select(g => (g.Field, g.State)).Should().Equal(
            ("mean", GoalState.Proposed), ("timeInRangePercent", GoalState.Active), ("cv", GoalState.Active));
        store.Sites[site][0].Should().Be(visitors);
    }

    [Fact]
    public async Task A_proposal_with_the_terms_of_a_row_and_another_author_is_not_that_row()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var visitors = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 50, null, null),
            Persona, false, Now, CancellationToken.None));

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "tom", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        store.Sites[site].Select(g => (g.Id == visitors.Id, g.State, g.ProposedBy)).Should().Equal(
            (true, GoalState.Proposed, (Guid?)Persona), (false, GoalState.Active, (Guid?)Owner));
    }

    [Fact]
    public async Task A_seed_that_stopped_part_way_is_finished_on_the_goals_it_wrote()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var proposal = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, null, null),
            Persona, false, Now.AddDays(-21), CancellationToken.None));

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "sam", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        var goals = store.Sites[site];
        goals.Select(g => (g.Field, g.State)).Should().Equal(("timeInRangePercent", GoalState.Active), ("cv", GoalState.Active));
        (goals[0].Id, goals[0].AgreedAt).Should().Be((proposal.Id, (DateTime?)Now.AddDays(-20)));
    }

    [Fact]
    public async Task A_first_step_written_alone_is_reached_on_the_date_of_the_seed_and_replaced()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var first = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 55, null, null),
            Owner, true, Now.AddDays(-28), CancellationToken.None));

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "liam", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        var goals = store.Sites[site];
        (goals[0].Id, goals[0].State, goals[0].ReachedAt).Should().Be((first.Id, GoalState.Reached, (DateTime?)Now.AddDays(-14)));
        (goals[1].PreviousGoalId, goals[1].State).Should().Be(((Guid?)first.Id, GoalState.Active));
    }

    [Fact]
    public async Task A_first_step_the_judging_reached_first_is_not_reached_again()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var first = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 55, null, null),
            Owner, true, Now.AddDays(-28), CancellationToken.None));
        (await store.For(site).RecordReachedAsync(first.Id, Now.AddHours(-1), CancellationToken.None)).Should().BeTrue();

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "liam", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        store.Sites[site].Select(g => (g.State, g.ReachedAt)).Should().Equal(
            (GoalState.Reached, (DateTime?)Now.AddHours(-1)), (GoalState.Active, (DateTime?)null));
    }

    [Fact]
    public async Task A_refused_reached_event_stops_the_seed()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var goals = new Mock<IGoalRepository>();
        goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Goal>());
        goals.Setup(g => g.CreateAsync(It.IsAny<GoalDraft>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns((GoalDraft draft, Guid subject, bool byOwner, DateTime at, CancellationToken ct) =>
                store.For(site).CreateAsync(draft, subject, byOwner, at, ct));
        goals.Setup(g => g.RecordReachedAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var seed = () => DemoClinicSeeds.SeedGoalsAsync(goals.Object, "liam", Owner, Persona, Now, Log, CancellationToken.None);

        await seed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reached*");
        goals.Verify(
            g => g.CreateAsync(It.IsAny<GoalDraft>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once, "no next step is written over a first step with no reached event");
    }

    [Fact]
    public async Task Of_two_goals_with_the_terms_and_author_of_a_row_the_older_is_that_row()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "rory", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();
        var seeded = store.Sites[site].Single();
        Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeAbove", 14, GoalComparison.AtMost, 25, null, null), Persona, false, Now, CancellationToken.None));

        DemoClinicSeeds.SeededOf(DemoClinicSeeds.Goals["rory"], store.Sites[site], Owner, Persona).Should().Equal(seeded);
    }

    [Fact]
    public void A_goal_whose_author_is_gone_is_the_row_its_terms_name()
    {
        var left = new Goal(
            Guid.CreateVersion7(), "glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 50, null, GoalState.Active,
            null, null, null, Now.AddDays(-7), null, Now, [new GoalEvent(GoalEventKind.Set, null, null, Now.AddDays(-7))]);

        DemoClinicSeeds.SeededOf(DemoClinicSeeds.Goals["tom"], [left], Owner, Persona).Should().Equal(left);
    }

    [Fact]
    public void A_next_step_whose_goal_is_not_written_is_not_written()
    {
        var next = new Goal(
            Guid.CreateVersion7(), "glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, null, GoalState.Proposed,
            null, Owner, null, null, null, Now, []);

        DemoClinicSeeds.SeededOf(DemoClinicSeeds.Goals["liam"], [next], Owner, Persona).Select(g => g?.Id).Should().Equal(new Guid?[] { null, null });
    }

    [Fact]
    public async Task A_reset_removes_each_proposal_that_is_no_row_and_keeps_the_rows_and_any_other_goal()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "rory", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();
        var seeded = store.Sites[site].Single();
        Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeAbove", 14, GoalComparison.AtMost, 25, null, null), Persona, false, Now, CancellationToken.None));
        Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "cv", 14, GoalComparison.AtMost, 33, null, null), Persona, false, Now, CancellationToken.None));
        var older = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "mean", 14, GoalComparison.AtMost, 150, null, null), Owner, true, Now, CancellationToken.None));

        (await DemoClinicSeeds.ResetGoalsAsync(store.For(site), "rory", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        store.Sites[site].Should().Equal(seeded, older);
        (await DemoClinicSeeds.ResetGoalsAsync(store.For(site), "rory", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_reset_of_a_person_with_no_row_removes_every_proposal()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, null, null), Persona, false, Now,
            CancellationToken.None));

        (await DemoClinicSeeds.ResetGoalsAsync(store.For(site), "maddie", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        store.Sites[site].Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_write_is_logged_and_leaves_its_row_unseeded()
    {
        var goals = new Mock<IGoalRepository>();
        goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Goal>());
        goals.Setup(g => g.CreateAsync(It.IsAny<GoalDraft>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoalWrite.Refused(GoalChange.ActiveForFact));
        var log = new Mock<ILogger>();

        (await DemoClinicSeeds.SeedGoalsAsync(goals.Object, "tom", Owner, Persona, Now, log.Object, CancellationToken.None))
            .Should().BeFalse();

        VerifyWarned(log, "ActiveForFact", Times.Once());
    }

    [Fact]
    public async Task A_row_an_active_goal_of_an_earlier_seed_holds_is_logged_and_the_other_rows_are_written()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var earlier = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 65, null, null),
            Owner, true, Now.AddDays(-30), CancellationToken.None));
        var log = new Mock<ILogger>();

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "sam", Owner, Persona, Now, log.Object, CancellationToken.None))
            .Should().BeTrue();

        store.Sites[site].Select(g => (g.Field, g.Value, g.State)).Should().Equal(
            ("timeInRangePercent", 65.0, GoalState.Active), ("cv", 36.0, GoalState.Active));
        store.Sites[site][0].Should().Be(earlier);
        VerifyWarned(log, "ActiveForFact", Times.Once());
    }

    [Fact]
    public async Task A_first_step_that_cannot_be_seeded_takes_its_next_step_with_it()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var earlier = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 60, null, null),
            Owner, true, Now.AddDays(-30), CancellationToken.None));
        var log = new Mock<ILogger>();

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "liam", Owner, Persona, Now, log.Object, CancellationToken.None))
            .Should().BeFalse();

        store.Sites[site].Should().Equal(earlier);
        VerifyWarned(log, "ActiveForFact", Times.Once());
    }

    [Fact]
    public async Task A_refused_acceptance_is_logged_and_leaves_the_proposal_waiting()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var goals = new Mock<IGoalRepository>();
        goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Goal>());
        goals.Setup(g => g.CreateAsync(It.IsAny<GoalDraft>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns((GoalDraft draft, Guid subject, bool byOwner, DateTime at, CancellationToken ct) =>
                store.For(site).CreateAsync(draft, subject, byOwner, at, ct));
        goals.Setup(g => g.AcceptAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoalWrite.Refused(GoalChange.ActiveForFact));
        var log = new Mock<ILogger>();

        (await DemoClinicSeeds.SeedGoalsAsync(goals.Object, "sam", Owner, Persona, Now, log.Object, CancellationToken.None))
            .Should().BeTrue();

        store.Sites[site].Should().HaveCount(2).And.OnlyContain(g => g.State == GoalState.Proposed);
        VerifyWarned(log, "ActiveForFact", Times.Exactly(2));
    }

    [Fact]
    public async Task A_visitors_proposal_made_at_its_own_time_is_never_a_row_and_a_reset_removes_it()
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        var visitors = Written(await store.For(site).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, null, null),
            Persona, false, Now, CancellationToken.None));

        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), "sam", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        var goals = store.Sites[site];
        goals.Select(g => (g.Id == visitors.Id, g.Field, g.State)).Should().Equal(
            (true, "timeInRangePercent", GoalState.Proposed),
            (false, "timeInRangePercent", GoalState.Active),
            (false, "cv", GoalState.Active));
        (goals[1].Events[0].At, goals[1].AgreedAt).Should().Be((Now.AddDays(-21), (DateTime?)Now.AddDays(-20)));

        (await DemoClinicSeeds.ResetGoalsAsync(store.For(site), "sam", Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();

        store.Sites[site].Select(g => g.Id).Should().NotContain(visitors.Id).And.HaveCount(2);
    }

    [Fact]
    public void Every_row_is_dated_back_further_than_a_goal_made_at_its_own_time()
    {
        DemoClinicSeeds.Goals.Values.SelectMany(rows => rows)
            .Should().OnlyContain(row => TimeSpan.FromDays(row.SetDaysAgo) > DemoClinicSeeds.Backdated);
    }

    private static void VerifyWarned(Mock<ILogger> log, string text, Times times) =>
        log.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains(text)),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    private static InMemoryGoals Store() => new(new FakeTimeProvider(new DateTimeOffset(Now)));

    private static Goal Written(GoalWrite write)
    {
        write.Change.Should().Be(GoalChange.Changed);
        return write.Goal!;
    }

    private static async Task<IReadOnlyList<Goal>> SeedAsync(string key)
    {
        var store = Store();
        var site = Guid.CreateVersion7();
        (await DemoClinicSeeds.SeedGoalsAsync(store.For(site), key, Owner, Persona, Now, Log, CancellationToken.None)).Should().BeTrue();
        return store.Sites[site];
    }
}
