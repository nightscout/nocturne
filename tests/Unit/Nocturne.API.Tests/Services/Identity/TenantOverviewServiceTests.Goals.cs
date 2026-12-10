using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Xunit;
using static Nocturne.API.Tests.Services.Identity.TenantOverviewTestKit;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// A person's goals in the overview: whose goals the overview reads, in which scope, and what it does with what the
/// judging states. What a goal's judging states is <c>FlagFactEvaluatorTests</c>.
/// </summary>
public partial class TenantOverviewServiceTests
{
    private static Goal GoalOf(string field) =>
        new(Guid.NewGuid(), "glucose_statistics", field, 14, GoalComparison.AtLeast, 70, null, GoalState.Active, null, null, null,
            null, null, DateTime.UnixEpoch, []);

    /// <summary>A goal store of each tenant, recording its reads.</summary>
    private sealed class GoalStores
    {
        public Dictionary<Guid, IReadOnlyList<Goal>> Goals { get; } = [];
        public List<Guid> Read { get; } = [];

        public IGoalRepository Of(Guid tenantId)
        {
            var store = new Mock<IGoalRepository>();
            store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                lock (Read)
                    Read.Add(tenantId);
                return Goals.GetValueOrDefault(tenantId) ?? [];
            });
            return store.Object;
        }
    }

    /// <summary>A time zone store that counts its reads.</summary>
    private sealed class Zones
    {
        public int Read;

        public ITherapySettingsResolver Resolver()
        {
            var store = new Mock<ITherapySettingsResolver>();
            store.Setup(s => s.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Callback(() => Interlocked.Increment(ref Read)).ReturnsAsync("Pacific/Auckland");
            return store.Object;
        }
    }

    private static TenantOverviewGoals Stated() =>
        new(TenantOverviewGoalsState.Judged, [], 1, 2, 0);

    [Fact]
    public async Task A_read_that_asks_for_goals_gives_each_person_their_own_goals_as_the_judging_states_them()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var alice = SeedMembership(options, subjectId, "alice", [Scope.GlucoseRead, Scope.ReportsRead]);
        var bob = SeedMembership(options, subjectId, "bob", [Scope.GlucoseRead, Scope.ReportsRead]);
        var stores = new GoalStores { Goals = { [alice] = [GoalOf("timeInRangePercent")], [bob] = [GoalOf("timeBelow"), GoalOf("cv")] } };
        var rules = new ScriptedRules { Goals = { [alice] = Stated(), [bob] = Stated() } };

        var response = await NewService(options, fakes: QuietFakes(alice, bob), flagRules: rules, goalsOf: stores.Of)
            .GetOverviewAsync(
                subjectId, FullTokenScopes, AuthType.SessionCookie, OverviewRuleSet.Fixed, PeopleQuery.Empty, goals: true);

        rules.GoalsBegunFor.Should().Equal(true);
        rules.GoalsJudged[alice].Should().BeSameAs(stores.Goals[alice], "each person is judged on the goals of their own site");
        rules.GoalsJudged[bob].Should().BeSameAs(stores.Goals[bob]);
        response.Tenants.Single(t => t.TenantId == alice).Goals.Should().BeSameAs(rules.Goals[alice]);
        response.Tenants.Single(t => t.TenantId == bob).Goals.Should().BeSameAs(rules.Goals[bob]);
        stores.Read.Should().BeEquivalentTo([alice, bob], "one read of the goals a person");
    }

    /// <summary>
    /// The store reads the overview adds for a page of people with goals, as the pull request's cost table states them:
    /// one read of the goals a person a minute (<see cref="TenantOverviewService.GoalsKeep"/>), however often the page
    /// polls, and one read of the time zone with it only for a person with a due date.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(25)]
    public async Task A_page_that_polls_reads_each_persons_goals_once_and_a_time_zone_only_where_a_goal_is_due(int people)
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 22, 0, 0, TimeSpan.Zero));
        var dated = SeedMembership(options, subjectId, "dated", [Scope.GlucoseRead, Scope.ReportsRead]);
        var undated = Enumerable.Range(0, people - 1)
            .Select(i => SeedMembership(options, subjectId, $"undated{i}", [Scope.GlucoseRead, Scope.ReportsRead]))
            .ToList();
        var stores = new GoalStores { Goals = { [dated] = [GoalOf("timeInRangePercent") with { DueOn = new DateOnly(2026, 12, 31) }] } };
        foreach (var person in undated)
            stores.Goals[person] = [GoalOf("timeInRangePercent")];
        var zones = new Zones();
        var rules = new ScriptedRules();
        var service = NewService(
            options, fakes: QuietFakes([dated, .. undated]), clock: clock, flagRules: rules, goalsOf: stores.Of, zones: zones.Resolver());

        const int polls = 5;
        for (var poll = 0; poll < polls; poll++)
        {
            await service.GetOverviewAsync(
                subjectId, FullTokenScopes, AuthType.SessionCookie, OverviewRuleSet.Fixed, PeopleQuery.Empty, goals: true);
        }

        stores.Read.Should().HaveCount(people, "the goals are kept between polls");
        zones.Read.Should().Be(1, "only the person with a due date has their time zone read, with their goals");
        rules.Judged.Should().HaveCount(people * polls);
        rules.TodayJudged[dated].Should().Be(new DateOnly(2026, 11, 30), "22:00 UTC is the next day in the person's zone");
        rules.TodayJudged.Where(t => t.Key != dated).Should().OnlyContain(t => t.Value == null);
    }

    [Fact]
    public async Task A_goal_write_shows_on_the_next_read_of_the_people_page()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var person = SeedMembership(options, subjectId, "person", [Scope.GlucoseRead, Scope.ReportsRead]);
        var first = GoalOf("timeInRangePercent");
        var stores = new GoalStores { Goals = { [person] = [first] } };
        var rules = new ScriptedRules();
        var services = new ServiceCollection();
        var service = NewService(options, fakes: QuietFakes(person), flagRules: rules, goalsOf: stores.Of, registered: services);
        Task ReadAsync() => service.GetOverviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, OverviewRuleSet.Fixed, PeopleQuery.Empty, goals: true);
        await ReadAsync();
        await ReadAsync();
        var kept = stores.Read.Count;

        // What a goal write does: the goals controller and the daily judging clear the family for the tenant.
        IReadOnlyList<Goal> written = [first, GoalOf("timeBelow")];
        stores.Goals[person] = written;
        await using (var scope = services.BuildServiceProvider().CreateAsyncScope())
        {
            ((SettableTenantAccessor)scope.ServiceProvider.GetRequiredService<ITenantAccessor>())
                .SetTenant(new TenantContext(person, "person", "Person", true, false));
            await scope.ServiceProvider.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.Goals);
        }
        await ReadAsync();

        kept.Should().Be(1, "the goals are kept between reads");
        stores.Read.Should().HaveCount(2, "the write cleared the keep");
        rules.GoalsJudged[person].Should().BeSameAs(written, "the read after a write judges the goals as written");
    }

    [Fact]
    public async Task A_read_that_does_not_ask_for_goals_reads_none_and_begins_no_judging_for_them()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var person = SeedMembership(options, subjectId, "person", [Scope.GlucoseRead, Scope.ReportsRead]);
        var stores = new GoalStores();
        var rules = new ScriptedRules { Goals = { [person] = Stated() } };

        var fixedOnly = await NewService(options, fakes: QuietFakes(person), flagRules: rules, goalsOf: stores.Of)
            .GetOverviewAsync(subjectId, FullTokenScopes, AuthType.SessionCookie, OverviewRuleSet.Fixed, PeopleQuery.Empty);
        var ruled = await NewService(options, fakes: QuietFakes(person), flagRules: rules, goalsOf: stores.Of)
            .GetOverviewAsync(subjectId, FullTokenScopes, AuthType.SessionCookie, OverviewRuleSet.All, PeopleQuery.Empty);

        rules.GoalsBegunFor.Should().Equal(false);
        stores.Read.Should().BeEmpty();
        fixedOnly.Tenants.Single().Goals.Should().BeNull();
        ruled.Tenants.Single().Goals.Should().BeNull();
    }

    [Fact]
    public async Task A_person_the_caller_may_not_read_reports_for_carries_no_goals_and_their_goals_are_not_read()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var glucoseOnly = SeedMembership(options, subjectId, "glucose", [Scope.GlucoseRead]);
        var stores = new GoalStores { Goals = { [glucoseOnly] = [GoalOf("timeInRangePercent")] } };
        var rules = new ScriptedRules { Goals = { [glucoseOnly] = Stated() } };

        var response = await NewService(options, fakes: QuietFakes(glucoseOnly), flagRules: rules, goalsOf: stores.Of)
            .GetOverviewAsync(
                subjectId, FullTokenScopes, AuthType.SessionCookie, OverviewRuleSet.Fixed, PeopleQuery.Empty, goals: true);

        stores.Read.Should().BeEmpty();
        rules.GoalsJudged[glucoseOnly].Should().BeNull();
        response.Tenants.Single().Goals.Should().BeNull();
    }

    [Fact]
    public async Task A_member_limited_to_24_hours_still_has_their_goals_read_so_the_judging_can_state_the_reason()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var limited = SeedMembership(options, subjectId, "limited", [Scope.GlucoseRead, Scope.ReportsRead], limitTo24Hours: true);
        var stores = new GoalStores { Goals = { [limited] = [GoalOf("timeInRangePercent")] } };
        var rules = new ScriptedRules { Goals = { [limited] = Stated() } };

        var response = await NewService(options, fakes: QuietFakes(limited), flagRules: rules, goalsOf: stores.Of)
            .GetOverviewAsync(
                subjectId, FullTokenScopes, AuthType.SessionCookie, OverviewRuleSet.Fixed, PeopleQuery.Empty, goals: true);

        rules.Judged.Single().Person.MembershipLimitTo24Hours.Should().BeTrue();
        rules.GoalsJudged[limited].Should().BeSameAs(stores.Goals[limited]);
        response.Tenants.Single().Goals.Should().BeSameAs(rules.Goals[limited]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_person_whose_reads_failed_carries_failed_goals_only_when_goals_were_asked_for(bool goals)
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var broken = SeedMembership(options, subjectId, "broken", [Scope.GlucoseRead, Scope.ReportsRead]);
        var stores = new GoalStores { Goals = { [broken] = [GoalOf("timeInRangePercent")] } };

        var response = await NewService(options, failingTenantId: broken, flagRules: new ScriptedRules(), goalsOf: stores.Of)
            .GetOverviewAsync(
                subjectId, FullTokenScopes, AuthType.SessionCookie, OverviewRuleSet.Fixed, PeopleQuery.Empty, goals: goals);

        var stated = response.Tenants.Single().Goals;
        if (goals)
            stated.Should().BeEquivalentTo(new TenantOverviewGoals(TenantOverviewGoalsState.Failed, [], 0, 0, 0));
        else
            stated.Should().BeNull();
    }
}
