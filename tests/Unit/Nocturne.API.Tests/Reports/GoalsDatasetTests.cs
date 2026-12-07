using System.Text.Json;
using FluentAssertions;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Reports.Goals;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The <c>goals</c> dataset: a person's goals as steps, read as the goals API reads them. Which goals are steps, where
/// each starts and ends, the value in the reader's unit, the reached date only for a reader who can check the fact,
/// the parameters that choose goals, and the steps mark that draws them.
/// </summary>
public class GoalsDatasetTests
{
    private static readonly DateTimeOffset Now = RecordDatasetTests.Now;
    private static readonly string[] Full = [Scope.ReportsRead, Scope.GlucoseRead];

    private static long Ms(DateTimeOffset at) => at.ToUnixTimeMilliseconds();

    private static Goal GoalOf(
        string field = "timeInRangePercent",
        double value = 70,
        GoalState state = GoalState.Active,
        DateTimeOffset? agreed = null,
        DateTimeOffset? ended = null,
        DateOnly? due = null,
        Guid? previous = null,
        DateTimeOffset? reached = null,
        GoalComparison comparison = GoalComparison.AtLeast,
        Guid? id = null) =>
        new(id ?? Guid.NewGuid(), "glucose_statistics", field, 14, comparison, value, due, state, previous, Guid.NewGuid(),
            agreed is null ? null : Guid.NewGuid(), agreed?.UtcDateTime, ended?.UtcDateTime, (agreed ?? Now.AddDays(-60)).UtcDateTime,
            reached is { } at ? [new GoalEvent(GoalEventKind.Reached, null, null, at.UtcDateTime)] : []);

    /// <summary>A goal a next step replaced at <paramref name="ended"/>, reached first when <paramref name="reached"/> is given.</summary>
    private static Goal ReplacedOf(DateTimeOffset agreed, DateTimeOffset ended, DateTimeOffset? reached = null)
    {
        var goal = GoalOf(state: reached is null ? GoalState.Retired : GoalState.Reached, agreed: agreed, ended: ended, reached: reached);
        return goal with { Events = [.. goal.Events, new GoalEvent(GoalEventKind.Replaced, Guid.NewGuid(), null, ended.UtcDateTime)] };
    }

    private static RecordDatasetTests.Harness HarnessWith(params Goal[] goals)
    {
        var harness = new RecordDatasetTests.Harness();
        harness.Goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(goals);
        return harness;
    }

    private static ReportSpec Spec(string json, bool useMmol = false)
    {
        var validation = RecordDatasetTests.Validator.Validate(JsonDocument.Parse(json).RootElement, useMmol);
        return validation.IsValid ? validation.Spec! : throw new InvalidOperationException(string.Join("; ", validation.Errors));
    }

    private static IReadOnlyList<(string Path, string Message)> Errors(string json) =>
        [.. RecordDatasetTests.Validator.Validate(JsonDocument.Parse(json).RootElement).Errors.Select(e => (e.Path, e.Message))];

    private const string TimeInRangeGoals = """{ "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "timeInRangePercent" } }""";

    private static string StepsSpec(string dataset = TimeInRangeGoals, string bindings = "null", int hours = 2160, string? range = null) => $$"""
        { "version": 1, "range": {{range ?? "{ \"hours\": " + hours + " }"}}, "panels": [
          { "kind": "chart", "tracks": [ { "layers": [ { "dataset": {{dataset}}, "mark": "steps", "bindings": {{bindings}} } ] } ] } ] }
        """;

    private static async Task<ReportLayerResult> StepsAsync(
        RecordDatasetTests.Harness harness, string dataset = TimeInRangeGoals, bool clamped = false, bool useMmol = false,
        params string[] scopes)
    {
        var (runner, context, _) = clamped ? harness.ArrangeClamped(scopes.Length == 0 ? Full : scopes) : harness.Arrange(scopes.Length == 0 ? Full : scopes);
        var result = await runner.RunAsync(Spec(StepsSpec(dataset), useMmol), context with { UseMmol = useMmol }, CancellationToken.None);
        return result.Panels.Single().Tracks!.Single().Layers.Single();
    }

    private static async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> TableAsync(
        RecordDatasetTests.Harness harness, string range = """{ "hours": 2160 }""")
    {
        var (runner, context, _) = harness.Arrange(Full);
        var result = await runner.RunAsync(Spec($$"""
            { "version": 1, "range": {{range}}, "panels": [ { "kind": "table", "dataset": { "name": "goals" } } ] }
            """), context, CancellationToken.None);
        return result.Panels.Single().Rows;
    }

    // ---- the catalogue and the mark ----

    [Fact]
    public void The_dataset_is_in_the_catalogue_drawn_as_steps_with_its_goal_selection()
    {
        var goals = ReportCatalogueTests.Catalogue(false, Scope.ReportsRead).Datasets.Single(d => d.Name == "goals");

        goals.Marks.Select(m => m.Name).Should().Equal("steps", "points");
        var steps = goals.Marks[0];
        steps.DefaultBindings.Start.Should().Be("start");
        steps.DefaultBindings.End.Should().Be("end");
        steps.DefaultBindings.Y.Should().BeNull("no fact is chosen, so no fact's values are the goals' values");
        steps.DefaultBindings.Reached.Should().Be("reached");
        steps.Bindings.Select(b => (b.Key, b.Required)).Should().Equal(("start", true), ("end", true), ("y", true), ("reached", false));
        steps.Bindings.Single(b => b.Key == "y").Fields.Should().Contain(["timeInRangePercent", "mean", "cv"]).And.NotContain(["start", "comparison"]);
        goals.Marks[1].DefaultBindings.X.Should().Be("due");
        goals.Marks[1].DefaultBindings.Y.Should().BeNull();
        goals.Fields.Single(f => f.Name == "mean").Unit.Should().Be("mg/dL");
        goals.Fields.Single(f => f.Name == "timeInRangePercent").Permitted.Should().BeTrue();
        goals.Permitted.Should().BeTrue();
    }

    [Fact]
    public void Every_dataset_with_a_period_fact_is_a_fact_source_and_no_two_fact_fields_share_a_name()
    {
        var sources = ReportSpecValidatorTests.Registry.All
            .Where(d => FlagFacts.Of(d).Any(f => f.FlagFact!.Kind == ReportFlagFactKind.Period))
            .Select(d => d.Name);

        GoalsDataset.FactSources.Select(d => d.Name).Should().BeEquivalentTo(sources);
        new GoalsDataset().Fields.Select(f => f.Name).Should().OnlyHaveUniqueItems();
        GoalsDataset.FactFields.Values.Should().OnlyContain(f => f.Scope == null && f.FlagFact == null);
    }

    [Fact]
    public void A_mark_names_the_parameters_that_choose_one_fact()
    {
        var dataset = new GoalsDataset();

        dataset.DefaultBindings(ReportMark.Steps, new GoalsParameters { Fact = new GoalFactParameter { Dataset = "glucose_statistics", Field = "cv" } })!
            .Y.Should().Equal("cv");
        dataset.DefaultBindings(ReportMark.Points, new GoalsParameters { Fact = new GoalFactParameter { Dataset = "glucose_statistics", Field = "mean" } })!
            .Y.Should().Equal("mean");
        dataset.DefaultBindings(ReportMark.Steps)!.Y.Should().BeNull();
        dataset.DefaultBindings(ReportMark.Points)!.Y.Should().BeNull();
        dataset.DefaultBindings(ReportMark.Line).Should().BeNull();
    }

    [Theory]
    [InlineData("""{ "name": "goals", "goal": "next", "fact": { "dataset": "glucose_statistics", "field": "cv" } }""", "dataset.goal", "'next' is not a goal id.")]
    [InlineData("""{ "name": "goals", "goal": "0190a1b2-0000-7000-8000-000000000001" }""", "dataset.fact",
        "Send the fact of the goal with its id, or send the field to draw in 'y'.")]
    [InlineData("""{ "name": "goals", "fact": { "dataset": "glucose_series", "field": "glucose" } }""",
        "dataset.fact.dataset", "'glucose_series' has no facts a goal can name. Send one of: glucose_statistics, aid_use, system_events, steps, sleep, meter_glucose, alert_instances, compression_lows, heart_rate, meal_habits.")]
    [InlineData("""{ "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "readings" } }""",
        "dataset.fact.field", "'readings' is not a fact of Glucose statistics that a goal can name.")]
    [InlineData("""{ "name": "goals", "fact": { "dataset": "glucose_statistics" } }""", "dataset.fact", "Send an object with this parameter's keys.")]
    public void A_goal_selection_that_names_no_goal_is_refused_at_the_parameter(string dataset, string path, string message)
    {
        Errors(StepsSpec(dataset)).Should().Contain(e => e.Path.EndsWith(path, StringComparison.Ordinal) && e.Message.Contains(message));
    }

    [Theory]
    [InlineData("steps")]
    [InlineData("points")]
    public void A_goals_layer_with_neither_a_fact_nor_a_y_is_refused(string mark)
    {
        var spec = $$"""
            { "version": 1, "range": { "hours": 2160 }, "panels": [
              { "kind": "chart", "tracks": [ { "layers": [ { "dataset": { "name": "goals" }, "mark": "{{mark}}" } ] } ] } ] }
            """;

        Errors(spec).Should().Contain(e => e.Path.EndsWith("dataset.fact", StringComparison.Ordinal)
            && e.Message == "Send the fact whose goals the layer draws, or send the field to draw in 'y'.");
    }

    [Theory]
    [InlineData("""{ "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "cv" } }""", "null")]
    [InlineData("""{ "name": "goals" }""", """{ "y": ["cv"] }""")]
    public void A_goals_layer_with_a_fact_or_a_y_is_accepted(string dataset, string bindings)
    {
        Errors(StepsSpec(dataset, bindings)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"none\"")]
    [InlineData("7")]
    public void A_panel_whose_tracks_or_layers_are_not_arrays_is_refused_without_reading_it_as_one(string notAnArray)
    {
        var tracks = $$"""{ "version": 1, "range": { "hours": 2160 }, "panels": [ { "kind": "chart", "tracks": {{notAnArray}} } ] }""";
        var layers = $$"""{ "version": 1, "range": { "hours": 2160 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": {{notAnArray}} } ] } ] }""";

        FluentActions.Invoking(() => Errors(tracks)).Should().NotThrow();
        FluentActions.Invoking(() => Errors(layers)).Should().NotThrow();
    }

    [Theory]
    [InlineData("""{ "y": ["timeInRangePercent", "mean"] }""", "bindings.y", "have different units")]
    [InlineData("""{ "y": ["comparison"], "start": "start", "end": "end" }""", "bindings.y", "A layer of steps needs number fields")]
    [InlineData("""{ "start": "comparison" }""", "bindings.start", "'comparison' is a category field. Send a field of kind time.")]
    [InlineData("""{ "reached": "mean" }""", "bindings.reached", "'mean' is a number field. Send a field of kind time.")]
    [InlineData("""{ "y": [] }""", "bindings.y", "Missing. Send the fields to draw.")]
    [InlineData("""{ "y": ["cv", "cv"] }""", "bindings.y", "A field is named twice.")]
    [InlineData("""{ "y": ["nope"] }""", "bindings.y", "'nope' is not a field here.")]
    [InlineData("""{ "y": ["nope", "cv"] }""", "bindings.y", "'nope' is not a field here.")]
    [InlineData("""{ "x": "start" }""", "bindings.x", "A layer of steps does not use 'x'.")]
    public void A_steps_layer_refuses_bindings_it_cannot_draw(string bindings, string path, string message)
    {
        Errors(StepsSpec(bindings: bindings)).Should().Contain(e => e.Path.EndsWith(path, StringComparison.Ordinal) && e.Message.Contains(message));
    }

    [Fact]
    public void A_layer_of_one_facts_goals_refuses_a_value_field_of_another_fact()
    {
        var errors = Errors(StepsSpec("""{ "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "cv" } }""",
            """{ "y": ["timeInRangePercent"] }"""));

        errors.Should().ContainSingle().Which.Should().Be((
            "panels[0].tracks[0].layers[0].bindings.y",
            "This layer reads only the goals of CV. Their values are in 'cv', not in 'timeInRangePercent'. Send [\"cv\"]."));
        Errors(StepsSpec("""{ "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "cv" } }""", """{ "y": ["cv"] }"""))
            .Should().BeEmpty();
        Errors(StepsSpec("""{ "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "cv" } }""", """{ "y": ["days"] }"""))
            .Should().BeEmpty("every row holds its goal's days");
    }

    [Fact]
    public void A_goals_panel_covers_up_to_183_days()
    {
        static string Days(int days) => $$"""{ "from": "2026-01-01T00:00:00Z", "to": "{{new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(days):O}}" }""";

        Errors(StepsSpec(range: Days(183))).Should().BeEmpty();
        Errors(StepsSpec(range: Days(184))).Should().ContainSingle()
            .Which.Message.Should().StartWith("Goals covers at most 183 days; this range is 184 days.");
    }

    [Fact]
    public void A_steps_layer_draws_its_fact_by_default_on_its_unit()
    {
        var layer = Spec(StepsSpec()).Panels[0].Tracks![0].Layers[0];

        layer.Bindings!.Y.Should().Equal("timeInRangePercent");
        layer.Unit.Should().Be("%");
        layer.XKind.Should().Be(ReportXKind.Time);
        layer.HasAxis.Should().BeTrue();
    }

    // ---- which goals are steps, and where they start and end ----

    [Fact]
    public async Task A_reached_step_carries_its_reached_date_and_ends_where_it_ended()
    {
        var agreed = Now.AddDays(-50);
        var ended = Now.AddDays(-10);
        var reached = Now.AddDays(-20);
        var layer = await StepsAsync(HarnessWith(GoalOf(state: GoalState.Reached, agreed: agreed, ended: ended, reached: reached)));

        layer.Title.Should().Be("Goals: Time in consensus range");
        layer.Mark.Should().Be(ReportMark.Steps);
        var row = layer.Rows.Single();
        row["start"].Should().Be(Ms(agreed));
        row["end"].Should().Be(Ms(ended));
        row["timeInRangePercent"].Should().Be(70.0);
        row["reached"].Should().Be(Ms(reached));
        row.Should().NotContainKey("met");
    }

    [Fact]
    public async Task A_goal_in_force_with_a_due_date_after_the_range_ends_at_the_range_with_no_due_date_drawn()
    {
        var harness = HarnessWith(GoalOf(agreed: Now.AddDays(-5), due: new DateOnly(2026, 11, 15)));

        var layer = await StepsAsync(harness);

        layer.Rows.Single()["end"].Should().Be(Ms(Now));
        layer.Summary.Should().Contain("since 2026-10-24. Due 2026-11-15.");
        var row = (await TableAsync(harness)).Single();
        row["due"].Should().BeNull();
        row["reached"].Should().BeNull();
    }

    [Fact]
    public async Task A_step_its_reached_time_and_its_due_date_are_cut_to_the_range()
    {
        var harness = HarnessWith(GoalOf(state: GoalState.Reached, agreed: new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero),
            ended: new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero), reached: new DateTimeOffset(2026, 10, 18, 0, 0, 0, TimeSpan.Zero),
            due: new DateOnly(2026, 10, 25)));
        var (runner, context, _) = harness.Arrange(Full);

        var layer = (await runner.RunAsync(Spec(StepsSpec(range: """{ "from": "2026-10-01T00:00:00Z", "to": "2026-10-15T00:00:00Z" }""")),
            context, CancellationToken.None)).Panels.Single().Tracks!.Single().Layers.Single();

        var row = layer.Rows.Single();
        row["start"].Should().Be(Ms(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero)));
        row["end"].Should().Be(Ms(new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero)));
        row["reached"].Should().BeNull();
        layer.Summary.Should().Contain("from 2026-09-01 to 2026-10-20. Due 2026-10-25. Reached 2026-10-18.");
        (await TableAsync(harness, """{ "from": "2026-10-01T00:00:00Z", "to": "2026-10-15T00:00:00Z" }""")).Single()["due"].Should().BeNull();
    }

    [Fact]
    public async Task A_reached_time_and_a_due_date_inside_the_range_are_drawn()
    {
        var harness = HarnessWith(GoalOf(state: GoalState.Reached, agreed: new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero),
            ended: new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero), reached: new DateTimeOffset(2026, 10, 8, 0, 0, 0, TimeSpan.Zero),
            due: new DateOnly(2026, 10, 10)));

        var row = (await TableAsync(harness, """{ "from": "2026-10-01T00:00:00Z", "to": "2026-10-15T00:00:00Z" }""")).Single();

        row["reached"].Should().Be(Ms(new DateTimeOffset(2026, 10, 8, 0, 0, 0, TimeSpan.Zero)));
        row["due"].Should().Be(Ms(new DateTimeOffset(2026, 10, 10, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task A_goal_still_in_force_past_its_due_date_is_drawn_to_the_end_of_the_range()
    {
        var harness = HarnessWith(GoalOf(agreed: Now.AddDays(-40), due: new DateOnly(2026, 10, 1)));

        (await StepsAsync(harness)).Rows.Single()["end"].Should().Be(Ms(Now));
    }

    [Fact]
    public async Task A_table_of_steps_has_the_due_date_comparison_and_state_of_each()
    {
        var harness = HarnessWith(
            GoalOf(agreed: Now.AddDays(-40), due: new DateOnly(2026, 10, 15)),
            GoalOf("timeBelow", 4, GoalState.Retired, Now.AddDays(-80), Now.AddDays(-60), comparison: GoalComparison.AtMost));
        var (runner, context, _) = harness.Arrange(Full);

        var panel = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 2160 }, "panels": [ { "kind": "table", "dataset": { "name": "goals" } } ] }
            """), context, CancellationToken.None)).Panels.Single();

        panel.Rows.Should().HaveCount(2);
        panel.Rows[0]["state"].Should().Be("retired");
        panel.Rows[0]["comparison"].Should().Be("at_most");
        panel.Rows[0]["due"].Should().BeNull();
        panel.Rows[0]["timeBelow"].Should().Be(4.0);
        panel.Rows[1]["due"].Should().Be(Ms(new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero)));
        panel.Rows[1]["comparison"].Should().Be("at_least");
        panel.Rows[1]["fact"].Should().Be("Time in consensus range");
        panel.Rows[1]["days"].Should().Be(14);
        panel.Summary.Should().Contain("Goals: 2 steps in the range.")
            .And.Contain("Time below consensus range at most 4 %, over 14 days")
            .And.Contain("from 2026-08-10 to 2026-08-30.")
            .And.Contain("since 2026-09-19. Due 2026-10-15.");
    }

    [Fact]
    public async Task A_proposed_goal_is_not_drawn_until_it_is_accepted_and_a_declined_goal_never_is()
    {
        var id = Guid.NewGuid();
        var proposed = GoalOf(state: GoalState.Proposed, id: id);
        var declined = GoalOf("cv", 36, GoalState.Declined, ended: Now.AddDays(-2));

        (await StepsAsync(HarnessWith(proposed, declined))).Rows.Should().BeEmpty();

        var accepted = proposed with { State = GoalState.Active, AgreedAt = Now.AddDays(-3).UtcDateTime };
        var row = (await StepsAsync(HarnessWith(accepted, declined))).Rows.Single();
        row["start"].Should().Be(Ms(Now.AddDays(-3)));
        row["end"].Should().Be(Ms(Now));
    }

    [Fact]
    public async Task The_first_step_of_a_chain_ends_where_the_next_starts()
    {
        var first = GoalOf(value: 60, state: GoalState.Reached, agreed: Now.AddDays(-60), ended: Now.AddDays(-25), reached: Now.AddDays(-30));
        var next = GoalOf(value: 70, agreed: Now.AddDays(-25), previous: first.Id);

        var rows = (await StepsAsync(HarnessWith(next, first))).Rows;

        rows.Select(r => r["timeInRangePercent"]).Should().Equal(60.0, 70.0);
        rows[0]["end"].Should().Be(rows[1]["start"]);
        rows[1]["end"].Should().Be(Ms(Now));
    }

    [Fact]
    public async Task One_goal_reads_it_and_the_steps_it_follows_and_one_fact_reads_that_facts_goals()
    {
        var first = GoalOf(value: 60, state: GoalState.Reached, agreed: Now.AddDays(-60), ended: Now.AddDays(-25));
        var next = GoalOf(value: 70, agreed: Now.AddDays(-25), previous: first.Id);
        var other = GoalOf("cv", 36, agreed: Now.AddDays(-10));

        const string Tir = """{ "dataset": "glucose_statistics", "field": "timeInRangePercent" }""";
        (await StepsAsync(HarnessWith(first, next, other), $$"""{ "name": "goals", "goal": "{{next.Id}}", "fact": {{Tir}} }"""))
            .Rows.Select(r => r["start"]).Should().Equal(Ms(Now.AddDays(-60)), Ms(Now.AddDays(-25)));
        (await StepsAsync(HarnessWith(first, next, other), $$"""{ "name": "goals", "goal": "{{first.Id}}", "fact": {{Tir}} }"""))
            .Rows.Should().ContainSingle();
        var cv = await StepsAsync(HarnessWith(first, next, other), """{ "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "cv" } }""");
        cv.Bindings.Y.Should().Equal("cv");
        cv.Rows.Single()["cv"].Should().Be(36.0);
    }

    [Fact]
    public async Task A_goal_id_with_no_goal_draws_nothing_and_says_so()
    {
        var layer = await StepsAsync(HarnessWith(GoalOf(agreed: Now.AddDays(-5))),
            $$"""{ "name": "goals", "goal": "{{Guid.NewGuid()}}", "fact": { "dataset": "glucose_statistics", "field": "timeInRangePercent" } }""");

        layer.Rows.Should().BeEmpty();
        layer.Summary.Should().Contain("no goal with this id came into force in the range");
    }

    [Fact]
    public async Task A_layer_of_one_goal_draws_the_field_of_the_fact_it_sends()
    {
        var cv = GoalOf("cv", 36, agreed: Now.AddDays(-10));
        var harness = HarnessWith(cv, GoalOf(agreed: Now.AddDays(-10)));

        var layer = await StepsAsync(harness, $$"""{ "name": "goals", "goal": "{{cv.Id}}", "fact": { "dataset": "glucose_statistics", "field": "cv" } }""");

        layer.Bindings.Y.Should().Equal("cv");
        layer.Rows.Single()["cv"].Should().Be(36.0);
    }

    [Fact]
    public async Task A_layer_of_one_goal_whose_fact_is_not_the_fact_it_sends_draws_nothing_and_says_so()
    {
        var cv = GoalOf("cv", 36, agreed: Now.AddDays(-10));

        var layer = await StepsAsync(HarnessWith(cv),
            $$"""{ "name": "goals", "goal": "{{cv.Id}}", "fact": { "dataset": "glucose_statistics", "field": "timeInRangePercent" } }""");

        layer.Rows.Should().BeEmpty();
        layer.Summary.Should().Be("Goals: the goal with this id is a goal of CV, not of Time in consensus range. The layer draws no steps.");
    }

    [Fact]
    public async Task A_layer_of_one_goal_with_no_fact_draws_the_y_it_sends()
    {
        var cv = GoalOf("cv", 36, agreed: Now.AddDays(-10));
        var (runner, context, _) = HarnessWith(cv).Arrange(Full);

        var layer = (await runner.RunAsync(Spec(StepsSpec($$"""{ "name": "goals", "goal": "{{cv.Id}}" }""", """{ "y": ["cv"] }""")),
            context, CancellationToken.None)).Panels.Single().Tracks!.Single().Layers.Single();

        layer.Rows.Single()["cv"].Should().Be(36.0);
    }

    [Fact]
    public async Task A_step_that_ended_before_the_range_or_a_goal_on_a_fact_the_engine_no_longer_has_is_not_drawn()
    {
        var harness = HarnessWith(
            GoalOf(state: GoalState.Retired, agreed: Now.AddDays(-200), ended: Now.AddDays(-150)),
            GoalOf("gone", agreed: Now.AddDays(-5)));

        (await StepsAsync(harness)).Rows.Should().BeEmpty();
    }

    // ---- what the reader sees ----

    [Fact]
    public async Task A_reader_who_may_not_see_the_fact_gets_the_step_without_its_reached_date()
    {
        var harness = HarnessWith(GoalOf(agreed: Now.AddDays(-50), reached: Now.AddDays(-20)));

        var row = (await StepsAsync(harness, scopes: Scope.ReportsRead)).Rows.Single();

        row["timeInRangePercent"].Should().Be(70.0);
        row["reached"].Should().BeNull();
    }

    [Fact]
    public async Task A_reader_limited_to_24_hours_gets_the_steps_in_force_and_no_reached_dates()
    {
        var harness = HarnessWith(
            GoalOf(agreed: Now.AddDays(-50), reached: Now.AddHours(-2)),
            GoalOf("cv", 36, GoalState.Reached, Now.AddDays(-50), Now.AddHours(-1), reached: Now.AddHours(-3)));
        const string Both = """{ "y": ["timeInRangePercent", "cv"] }""";

        async Task<ReportLayerResult> Read(bool clamped)
        {
            var (runner, context, _) = clamped ? harness.ArrangeClamped(Full) : harness.Arrange(Full);
            var result = await runner.RunAsync(Spec(StepsSpec("""{ "name": "goals" }""", Both, hours: 24)), context, CancellationToken.None);
            return result.Panels.Single().Tracks!.Single().Layers.Single();
        }

        (await Read(clamped: false)).Rows.Select(r => r["reached"]).Should().Equal(Ms(Now.AddHours(-2)), Ms(Now.AddHours(-3)));
        var layer = await Read(clamped: true);

        layer.Window.From.Should().Be(Ms(Now.AddHours(-24)));
        layer.Rows.Select(r => r.GetValueOrDefault("timeInRangePercent") ?? r.GetValueOrDefault("cv")).Should().Equal(70.0, 36.0);
        layer.Rows.Should().OnlyContain(r => r["reached"] == null);
        layer.Summary.Should().NotContain("Reached");
    }

    [Theory]
    [InlineData("missing scope")]
    [InlineData("24 hours")]
    public async Task A_reader_who_cannot_check_the_fact_cannot_tell_a_reached_replaced_step_from_an_unreached_one(string reason)
    {
        var harness = HarnessWith(
            ReplacedOf(Now.AddDays(-50), Now.AddHours(-1), reached: Now.AddHours(-3)),
            ReplacedOf(Now.AddDays(-50), Now.AddHours(-1)));
        var clamped = reason == "24 hours";
        const string Table = """
            { "version": 1, "range": { "hours": 2160 }, "panels": [ { "kind": "table", "dataset": { "name": "goals" } } ] }
            """;

        async Task<ReportPanelResult> Read(bool clampedReader, params string[] scopes)
        {
            var (runner, context, _) = clampedReader ? harness.ArrangeClamped(scopes) : harness.Arrange(scopes);
            return (await runner.RunAsync(Spec(Table), context, CancellationToken.None)).Panels.Single();
        }

        var owner = await Read(false, Full);
        owner.Rows.Select(r => r["state"]).Should().Equal("reached", "retired");
        owner.Rows[0]["reached"].Should().Be(Ms(Now.AddHours(-3)));

        var panel = clamped ? await Read(true, Full) : await Read(false, Scope.ReportsRead);

        var seen = panel.Rows.Select(r => r.Where(kv => kv.Key != "goal").ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
        seen.Should().HaveCount(2);
        seen[0].Should().Equal(seen[1]);
        seen[0]["state"].Should().Be("replaced");
        seen[0]["reached"].Should().BeNull();
        panel.Summary.Should().NotContain("Reached").And.NotContain("reached");
    }

    [Fact]
    public async Task A_goal_whose_terms_the_engine_no_longer_checks_keeps_its_record_only_for_a_reader_of_its_fact()
    {
        // 999 days is past what the engine checks, but the engine still names the fact, so its scopes still keep a
        // reader out; the 24-hour limit holds whatever the fact.
        var goal = ReplacedOf(Now.AddDays(-50), Now.AddHours(-1), reached: Now.AddHours(-3)) with { Days = 999 };
        var harness = HarnessWith(goal);
        var gate = new GoalJudge(new GoalCatalogue(ReportSpecValidatorTests.Registry, RecordDatasetTests.Validator));
        var withoutScope = gate.Gate(goal, new GoalReader(new HashSet<string> { Scope.ReportsRead }, false));
        withoutScope.Uncheckable.Should().Be(GoalUncheckableReason.MissingScope);
        withoutScope.MissingScope.Should().Be(Scope.GlucoseRead);
        gate.Gate(goal, new GoalReader(new HashSet<string>(Full), false)).Uncheckable.Should().Be(GoalUncheckableReason.UnknownFact);
        gate.Gate(goal, new GoalReader(new HashSet<string>(Full), true)).Uncheckable.Should().Be(GoalUncheckableReason.HistoryLimited);
        const string Table = """
            { "version": 1, "range": { "hours": 2160 }, "panels": [ { "kind": "table", "dataset": { "name": "goals" } } ] }
            """;

        foreach (var (clamped, scopes, state, reached) in new[]
                 {
                     (false, Full, "reached", (long?)Ms(Now.AddHours(-3))),
                     (false, new[] { Scope.ReportsRead }, "replaced", null),
                     (true, Full, "replaced", null),
                 })
        {
            var (runner, context, _) = clamped ? harness.ArrangeClamped(scopes) : harness.Arrange(scopes);
            var row = (await runner.RunAsync(Spec(Table), context, CancellationToken.None)).Panels.Single().Rows.Single();

            row["state"].Should().Be(state);
            row["reached"].Should().Be(reached);
        }
    }

    [Fact]
    public void A_goal_on_a_fact_the_engine_no_longer_has_keeps_its_record_for_a_reader_without_the_reports_scopes()
    {
        var goal = ReplacedOf(Now.AddDays(-50), Now.AddHours(-1), reached: Now.AddHours(-3)) with { Field = "gone" };
        var gate = new GoalJudge(new GoalCatalogue(ReportSpecValidatorTests.Registry, RecordDatasetTests.Validator));

        gate.Gate(goal, new GoalReader(new HashSet<string> { Scope.ReportsRead }, false)).ShowsRecord.Should().BeTrue();
        gate.Gate(goal, new GoalReader(new HashSet<string> { Scope.ReportsRead }, true)).ShowsRecord.Should().BeFalse();
    }

    [Fact]
    public async Task A_mmol_reader_gets_a_glucose_goal_in_mmol()
    {
        var harness = HarnessWith(GoalOf("mean", 154, agreed: Now.AddDays(-5)));

        var layer = await StepsAsync(harness, """{ "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "mean" } }""", useMmol: true);

        layer.Unit.Should().Be("mmol/L");
        layer.Rows.Single()["mean"].Should().Be(8.5);
    }

    // ---- with the measure on one report ----

    [Fact]
    public async Task The_time_in_range_goal_draws_as_steps_over_the_daily_time_in_range_beside_the_glucose_statistics()
    {
        var harness = HarnessWith(
            GoalOf(value: 40, state: GoalState.Reached, agreed: Now.AddDays(-12), ended: Now.AddDays(-6), reached: Now.AddDays(-8)),
            GoalOf(value: 50, agreed: Now.AddDays(-6)));
        var spec = Spec("""
            { "version": 1, "range": { "hours": 336 }, "panels": [
              { "kind": "chart", "title": "Time in range and its goal", "tracks": [ { "layers": [
                { "dataset": { "name": "daily_summary" }, "mark": "line", "bindings": { "x": "day", "y": ["timeInRange"] } },
                { "dataset": { "name": "goals", "fact": { "dataset": "glucose_statistics", "field": "timeInRangePercent" } }, "mark": "steps" } ] } ] },
              { "kind": "stat_tiles", "dataset": { "name": "glucose_statistics" }, "bindings": { "columns": ["timeInRangePercent"] } } ] }
            """);
        var (runner, context, _) = harness.Arrange(Full);

        var result = await runner.RunAsync(spec, context, CancellationToken.None);

        var chart = result.Panels[0];
        chart.Status.Should().Be(ReportPanelStatus.Ok);
        var (measure, goal) = (chart.Tracks![0].Layers[0], chart.Tracks[0].Layers[1]);
        measure.Status.Should().Be(ReportPanelStatus.Ok);
        goal.Status.Should().Be(ReportPanelStatus.Ok);
        goal.Unit.Should().Be(measure.Unit).And.Be("%");
        goal.Side.Should().Be(measure.Side);
        goal.Color.Should().BeNull();
        goal.Rows.Select(r => r["timeInRangePercent"]).Should().Equal(40.0, 50.0);
        goal.Rows[0]["end"].Should().Be(goal.Rows[1]["start"]);
        goal.Rows[0]["reached"].Should().Be(Ms(Now.AddDays(-8)));
        result.Panels[1].Status.Should().Be(ReportPanelStatus.Ok);
        result.Panels[1].Rows.Single()["timeInRangePercent"].Should().NotBeNull();
    }

    [Fact]
    public async Task A_chart_grid_does_not_fold_a_steps_layer()
    {
        var harness = HarnessWith(GoalOf(agreed: Now.AddDays(-5)), GoalOf("cv", 30, agreed: Now.AddDays(-4)));
        var (runner, context, _) = harness.Arrange(Full);

        var layer = (await runner.RunAsync(Spec("""
            { "version": 1, "range": { "hours": 240 }, "panels": [ { "kind": "chart", "grid": 60, "tracks": [ { "layers": [
              { "dataset": { "name": "goals" }, "mark": "steps", "bindings": { "y": ["timeInRangePercent", "cv"] } } ] } ] } ] }
            """), context, CancellationToken.None)).Panels[0].Tracks![0].Layers[0];

        layer.Context.Should().BeNull();
        layer.Rows.Should().HaveCount(2);
        layer.Title.Should().Be("Goals: Time in consensus range, CV");
    }

    [Fact]
    public async Task Due_dates_draw_as_points_at_the_goal_value()
    {
        var harness = HarnessWith(
            GoalOf(agreed: Now.AddDays(-5), due: new DateOnly(2026, 10, 25)),
            GoalOf(value: 80, agreed: Now.AddDays(-4), due: new DateOnly(2026, 10, 30)));
        var (runner, context, _) = harness.Arrange(Full);

        var layer = (await runner.RunAsync(Spec($$"""
            { "version": 1, "range": { "hours": 240 }, "panels": [ { "kind": "chart", "tracks": [ { "layers": [
              { "dataset": {{TimeInRangeGoals}}, "mark": "points" } ] } ] } ] }
            """), context, CancellationToken.None)).Panels[0].Tracks![0].Layers[0];

        layer.Bindings.X.Should().Be("due");
        layer.Rows.Should().Contain(r => Equals(r["due"], Ms(new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero))) && Equals(r["timeInRangePercent"], 70.0));
        layer.Rows.Should().Contain(r => Equals(r["timeInRangePercent"], 80.0) && r["due"] == null, "a due date after the range is not drawn");
    }
}
