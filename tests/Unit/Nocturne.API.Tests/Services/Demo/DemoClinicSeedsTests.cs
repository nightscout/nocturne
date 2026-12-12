using FluentValidation.TestHelper;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Demo;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Tests.Services.Demo;

[Trait("Category", "Unit")]
public class DemoClinicSeedsTests
{
    private static readonly Guid Persona = Guid.CreateVersion7();
    private static readonly DateTime Now = new(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string> ViewNames() => [.. DemoClinicSeeds.Views.Select(v => v.Name)];

    public static TheoryData<int> RuleIndexes() => [.. Enumerable.Range(0, DemoClinicSeeds.TeamRules.Count)];

    [Theory]
    [MemberData(nameof(ViewNames))]
    public void Each_seeded_view_is_one_a_member_could_save(string name)
    {
        var view = DemoClinicSeeds.Views.Single(v => v.Name == name);

        new PeopleViewRequestValidator()
            .TestValidate(new PeopleViewRequest(view.Name, view.Query, view.Lens, view.ReviewDays, view.Columns))
            .ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [MemberData(nameof(RuleIndexes))]
    public void Each_team_rule_is_one_a_manager_could_save(int index)
    {
        var rule = DemoClinicSeeds.TeamRules[index];

        new FlagRuleRequestValidator()
            .TestValidate(new FlagRuleRequest(rule.Dataset, rule.Field, rule.Days, rule.Comparison, rule.Value, rule.Level))
            .ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void The_team_rules_are_the_consensus_targets_over_two_weeks_and_the_rising_rate_and_none_gives_a_hazard()
    {
        DemoClinicSeeds.TeamRules.Select(r => (r.Dataset, r.Field, r.Days, r.Comparison, r.Value, r.Level)).Should().Equal(
            ("glucose_statistics", "timeVeryLow", (int?)14, FlagRuleComparison.Above, 1.0, NotificationUrgency.Warn),
            ("glucose_statistics", "timeBelow", (int?)14, FlagRuleComparison.Above, 4.0, NotificationUrgency.Warn),
            ("glucose_statistics", "timeInRangePercent", (int?)14, FlagRuleComparison.Below, 50.0, NotificationUrgency.Warn),
            ("glucose_statistics", "timeVeryHigh", (int?)14, FlagRuleComparison.Above, 10.0, NotificationUrgency.Info),
            ("glucose_statistics", "sensorWornPercent", (int?)14, FlagRuleComparison.Below, 70.0, NotificationUrgency.Info),
            (CurrentStatusParameters.Name, CurrentStatusDataset.GlucoseRate, (int?)null, FlagRuleComparison.Above, 3.0, NotificationUrgency.Warn));
    }

    [Fact]
    public void The_low_in_the_last_day_view_keeps_people_low_more_than_one_percent_of_the_day()
    {
        var filter = DemoClinicSeeds.Views.Single(v => v.Name == "Low in the last day").Query.Filters!.Single();

        filter.Should().BeEquivalentTo(new { Field = "timeBelow", Days = 1, Comparison = FlagRuleComparison.Above, Value = 1.0 });
    }

    [Fact]
    public void The_seeds_fit_under_the_limits()
    {
        DemoClinicSeeds.Views.Count.Should().BeLessThanOrEqualTo(PeopleViewLimits.PerViewer);
        DemoClinicSeeds.TeamRules.Count.Should().BeLessThanOrEqualTo(FlagRuleLimits.PerTeam);
        DemoClinicSeeds.Views.Select(v => v.Name.ToUpperInvariant()).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_persona_with_nothing_gets_every_view_and_no_rule()
    {
        var (views, rules) = Repositories([], []);

        await DemoClinicSeeds.SeedAsync(views.Object, rules.Object, Persona, CancellationToken.None);

        foreach (var view in DemoClinicSeeds.Views)
            views.Verify(v => v.CreateAsync(Persona, view, It.IsAny<CancellationToken>()), Times.Once);
        rules.Verify(r => r.CreateAsync(It.IsAny<Guid>(), It.IsAny<FlagRuleDraft>(), It.IsAny<CancellationToken>()), Times.Never);
        rules.Verify(r => r.DeleteAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_persona_holding_the_views_gets_nothing_more_and_loses_the_personal_rules_of_earlier_seeds()
    {
        var earlier = Held(new FlagRuleDraft(
            "glucose_statistics", "timeBelow", 1, FlagRuleComparison.Above, 0, NotificationUrgency.Hazard));
        var (views, rules) = Repositories(
            [.. DemoClinicSeeds.Views.Select(v => Held(v with { Name = v.Name.ToUpperInvariant() }))], [earlier]);

        await DemoClinicSeeds.SeedAsync(views.Object, rules.Object, Persona, CancellationToken.None);

        views.Verify(v => v.CreateAsync(It.IsAny<Guid>(), It.IsAny<PeopleViewDraft>(), It.IsAny<CancellationToken>()), Times.Never);
        rules.Verify(r => r.DeleteAsync(Persona, earlier.Id, It.IsAny<CancellationToken>()), Times.Once);
        rules.Verify(r => r.CreateAsync(It.IsAny<Guid>(), It.IsAny<FlagRuleDraft>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_replace_deletes_every_view_and_rule_the_persona_holds_and_gives_every_view_afresh()
    {
        var visitorView = Held(DemoClinicSeeds.Views[0] with { Name = "Visitor view" });
        var editedSeed = Held(DemoClinicSeeds.Views[1] with { ReviewDays = 30 });
        var earlierRule = Held(DemoClinicSeeds.TeamRules[0]);
        var views = new Mock<IPeopleViewRepository>();
        views.SetupSequence(v => v.GetOfSubjectAsync(Persona, It.IsAny<CancellationToken>()))
            .ReturnsAsync([visitorView, editedSeed])
            .ReturnsAsync([]);
        var rules = new Mock<IFlagRuleRepository>();
        rules.Setup(r => r.GetOfSubjectAsync(Persona, It.IsAny<CancellationToken>())).ReturnsAsync([earlierRule]);

        await DemoClinicSeeds.ReplaceAsync(views.Object, rules.Object, Persona, CancellationToken.None);

        views.Verify(v => v.DeleteAsync(Persona, visitorView.Id, It.IsAny<CancellationToken>()), Times.Once);
        views.Verify(v => v.DeleteAsync(Persona, editedSeed.Id, It.IsAny<CancellationToken>()), Times.Once);
        rules.Verify(r => r.DeleteAsync(Persona, earlierRule.Id, It.IsAny<CancellationToken>()), Times.Once);
        foreach (var view in DemoClinicSeeds.Views)
            views.Verify(v => v.CreateAsync(Persona, view, It.IsAny<CancellationToken>()), Times.Once);
        rules.Verify(r => r.CreateAsync(It.IsAny<Guid>(), It.IsAny<FlagRuleDraft>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static (Mock<IPeopleViewRepository> Views, Mock<IFlagRuleRepository> Rules) Repositories(
        IReadOnlyList<PeopleView> heldViews, IReadOnlyList<FlagRule> heldRules)
    {
        var views = new Mock<IPeopleViewRepository>();
        views.Setup(v => v.GetOfSubjectAsync(Persona, It.IsAny<CancellationToken>())).ReturnsAsync(heldViews);
        var rules = new Mock<IFlagRuleRepository>();
        rules.Setup(r => r.GetOfSubjectAsync(Persona, It.IsAny<CancellationToken>())).ReturnsAsync(heldRules);
        return (views, rules);
    }

    private static PeopleView Held(PeopleViewDraft draft) =>
        new(Guid.CreateVersion7(), draft.Name, 0, draft.Query, draft.Lens, draft.ReviewDays, draft.Columns, Now, Now);

    private static FlagRule Held(FlagRuleDraft draft) =>
        new(Guid.CreateVersion7(), draft.Dataset, draft.Field, draft.Days, draft.Comparison, draft.Value, draft.Level, Now, Now);
}
