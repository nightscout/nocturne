using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Goals;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Goals;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The goal catalogue: period facts only, the consensus presets each naming its source, and a goal refused with the
/// field named for an unknown fact, a live fact, days outside 1 to 90, and a value no fact of its kind can hold.
/// </summary>
[Trait("Category", "Unit")]
public class GoalCatalogueTests
{
    private static readonly GoalCatalogue Catalogue = new(
        ReportSpecValidatorTests.Registry,
        new ReportSpecValidator(ReportSpecValidatorTests.Registry, new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero))));

    private const string Statistics = "glucose_statistics";

    [Fact]
    public void A_goal_on_a_period_fact_within_its_checks_passes()
    {
        Catalogue.Check(Statistics, "timeInRangePercent", 14, GoalComparison.AtLeast, 70).Should().BeEmpty();
        Catalogue.CheckFact(Statistics, "mean", 90, GoalComparison.AtMost, 154).Condition!.Field.Unit.Should().Be("mg/dL");
    }

    [Fact]
    public void Every_period_fact_names_the_top_of_its_pin_bar()
    {
        foreach (var fact in Catalogue.Facts)
        {
            var name = (fact.Dataset, fact.Field.Name);
            GoalCatalogue.ScaleMaxes.Should().ContainKey(name, "a goal's pin needs the top of its bar");
            GoalCatalogue.ScaleMaxes[name].Should().BePositive();
            if (fact.Field.Unit == "%")
                GoalCatalogue.ScaleMaxes[name].Should().BeLessThanOrEqualTo(100, fact.Field.Name);
        }
        GoalCatalogue.ScaleMaxes.Keys.Should().BeSubsetOf(Catalogue.Facts.Select(f => (f.Dataset, f.Field.Name)), "an entry names a fact");
    }

    [Fact]
    public void Every_period_fact_is_listed_in_a_section_and_group_of_the_report_builders_signal_catalogue()
    {
        var sections = ReportWorkspace.Build(ReportSpecValidatorTests.Registry, new HashSet<string>()).Sections
            .ToDictionary(s => s.Id, s => s.Groups);
        foreach (var fact in Catalogue.Facts)
        {
            var name = (fact.Dataset, fact.Field.Name);
            GoalCatalogue.Places.Should().ContainKey(name, "the goal editor lists every fact under a section");
            var (section, group) = GoalCatalogue.Places[name];
            sections.Should().ContainKey(section, $"{name} is placed in a section the report builder lists");
            sections[section].Should().Contain(group, $"{name} is placed in a group of {section}");
        }
        GoalCatalogue.Places.Keys.Should().BeSubsetOf(Catalogue.Facts.Select(f => (f.Dataset, f.Field.Name)), "an entry names a fact");
    }

    [Fact]
    public void The_presets_for_a_chosen_target_group_come_first_and_every_other_groups_apart()
    {
        var (first, others) = GoalPresetSet.ForGroup(GoalCatalogue.PresetSets, DiabetesPopulation.Elderly);
        first.Select(s => s.Id).Should().Equal(GoalCatalogue.OlderAdultsId);
        others.Select(s => s.Id).Should().Equal(GoalCatalogue.ConsensusId);

        var (forPregnancy, notForPregnancy) = GoalPresetSet.ForGroup(GoalCatalogue.PresetSets, DiabetesPopulation.PregnancyType1);
        forPregnancy.Should().BeEmpty();
        notForPregnancy.Should().HaveCount(2);

        var (none, noOthers) = GoalPresetSet.ForGroup(GoalCatalogue.PresetSets, null);
        none.Should().BeSameAs(GoalCatalogue.PresetSets);
        noOthers.Should().BeEmpty();
    }

    [Fact]
    public void An_unknown_dataset_is_refused_at_the_dataset() =>
        Catalogue.Check("no_such_dataset", "timeInRangePercent", 14, GoalComparison.AtLeast, 70).Keys.Should().Equal("dataset");

    [Fact]
    public void An_unknown_fact_is_refused_at_the_field() =>
        Catalogue.Check(Statistics, "noSuchFact", 14, GoalComparison.AtLeast, 70).Keys.Should().Equal("field");

    [Fact]
    public void A_live_fact_is_refused_at_the_field()
    {
        var errors = Catalogue.Check("current_status", "hoursSinceReading", 14, GoalComparison.AtMost, 2);

        errors.Should().ContainKey("field");
        Catalogue.CheckFact("current_status", "hoursSinceReading", 14, GoalComparison.AtMost, 2).Condition.Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(91)]
    [InlineData(-3)]
    public void Days_outside_1_to_90_are_refused_at_the_days(int days)
    {
        var errors = Catalogue.Check(Statistics, "timeInRangePercent", days, GoalComparison.AtLeast, 70);

        errors.Keys.Should().Equal("days");
        errors["days"].Should().ContainSingle();
    }

    [Theory]
    [InlineData("timeInRangePercent", 101)]
    [InlineData("cv", 150)]
    [InlineData("timeBelow", -1)]
    [InlineData("mean", -5)]
    public void A_value_outside_the_facts_checks_is_refused_at_the_value(string field, double value) =>
        Catalogue.Check(Statistics, field, 14, GoalComparison.AtMost, value).Keys.Should().Equal("value");

    [Fact]
    public void A_glucose_value_over_100_passes_since_only_a_percent_is_capped() =>
        Catalogue.Check(Statistics, "mean", 14, GoalComparison.AtMost, 180).Should().BeEmpty();

    [Fact]
    public void The_facts_are_the_period_flag_facts_only()
    {
        Catalogue.Facts.Should().NotBeEmpty();
        Catalogue.Facts.Should().OnlyContain(f => f.Kind == "period");
        Catalogue.Facts.Should().NotContain(f => f.Dataset == "current_status");
    }

    [Fact]
    public void Every_preset_names_its_source_and_checks_as_a_goal()
    {
        Catalogue.Presets.Select(p => p.Id).Should().Equal(GoalCatalogue.ConsensusId, GoalCatalogue.OlderAdultsId);
        Catalogue.Presets.Should().OnlyContain(p => p.Source.StartsWith("International consensus on time in range, 2019", StringComparison.Ordinal));
        foreach (var preset in Catalogue.Presets.SelectMany(p => p.Goals))
            Catalogue.Check(preset.Dataset, preset.Field, preset.Days, preset.Comparison, preset.Value).Should().BeEmpty();
    }

    [Fact]
    public void The_consensus_sets_hold_the_published_targets()
    {
        string Terms(string id) => string.Join("; ", Catalogue.Presets.Single(p => p.Id == id).Goals
            .Select(g => $"{g.Field} {g.Comparison} {g.Value} over {g.Days}"));

        Terms(GoalCatalogue.ConsensusId).Should().Be(
            "timeInRangePercent AtLeast 70 over 14; timeBelow AtMost 4 over 14; timeAbove AtMost 25 over 14; cv AtMost 36 over 14");
        Terms(GoalCatalogue.OlderAdultsId).Should().Be("timeInRangePercent AtLeast 50 over 14; timeBelow AtMost 1 over 14");
    }

    [Fact]
    public void A_goals_comparison_is_the_engines_inclusive_one()
    {
        GoalCatalogue.EngineComparison(GoalComparison.AtLeast).Should().Be(FlagComparison.AtLeast);
        GoalCatalogue.EngineComparison(GoalComparison.AtMost).Should().Be(FlagComparison.AtMost);
    }

    [Fact]
    public void An_unknown_comparison_is_a_defect() =>
        FluentActions.Invoking(() => GoalCatalogue.EngineComparison((GoalComparison)9)).Should().Throw<ArgumentOutOfRangeException>();

    /// <summary>
    /// The web app's fixture of <c>GET /api/v4/goals/facts</c>, which its strip fact test checks the report figure strips
    /// against: each fact in it is the API's own, as the API writes it. A renamed or dropped fact fails here.
    /// </summary>
    [Fact]
    [Trait("Category", "Guard")]
    public void The_web_apps_goal_facts_fixture_is_what_the_api_lists()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(WebFixture("goal-facts.fixture.json")))!["facts"]!.AsArray();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        var listed = Catalogue.Facts.ToDictionary(
            f => $"{f.Dataset}.{f.Field.Name}", f => JsonSerializer.SerializeToNode(f, options)!);

        fixture.Should().NotBeEmpty();
        fixture.Should().OnlyContain(item => item!["goalInForceId"] == null, "the fixture is a person with no goals, whose facts state no goal in force");
        var facts = fixture.Select(item => item!["fact"]!).ToList();
        var differing = facts
            .Select(fact => $"{fact["dataset"]}.{fact["field"]!["name"]}")
            .Where((key, i) => !listed.TryGetValue(key, out var api) || !JsonNode.DeepEquals(facts[i], api))
            .Select(key => listed.TryGetValue(key, out var api) ? api.ToJsonString() : $"{key} is not listed");
        differing.Should().BeEmpty("each fixture fact is the API's");
        fixture.Select(item => $"{item!["fact"]!["dataset"]}.{item["fact"]!["field"]!["name"]} {item["section"]} {item["group"]}")
            .Should().Equal(fixture.Select(item =>
            {
                var (section, group) = GoalCatalogue.Places[((string)item!["fact"]!["dataset"]!, (string)item["fact"]!["field"]!["name"]!)];
                return $"{item["fact"]!["dataset"]}.{item["fact"]!["field"]!["name"]} {section} {group}";
            }), "each fixture fact is listed where the API lists it");
    }

    private static string WebFixture(string name) =>
        Path.Combine(RepoTree.Root, "src", "Web", "packages", "app", "src", "lib", "components", "reports", name);
}
