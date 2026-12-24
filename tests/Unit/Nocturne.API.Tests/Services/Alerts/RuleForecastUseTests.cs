using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// Whether a rule can still be true while the forecast is unknown is read off the tree the engine
/// describes, in the engine's three-valued logic.
/// </summary>
public class RuleForecastUseTests
{
    private const string Forecast = """{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}""";
    private const string Low = """{"type": "threshold", "threshold": {"operator": "<", "value": 54}}""";

    private static string All(params string[] conditions) =>
        $$$"""{"type": "composite", "composite": {"operator": "and", "conditions": [{{{string.Join(", ", conditions)}}}]}}""";

    private static string Any(params string[] conditions) =>
        $$$"""{"type": "composite", "composite": {"operator": "or", "conditions": [{{{string.Join(", ", conditions)}}}]}}""";

    private static string Not(string condition) => $$$"""{"type": "not", "not": {"child": {{{condition}}}}}""";

    private static string Sustained(string condition) =>
        $$$"""{"type": "sustained", "sustained": {"minutes": 10, "child": {{{condition}}}}}""";

    public static TheoryData<string, AlertForecastUse> Trees => new()
    {
        { Forecast, AlertForecastUse.Required },
        { Low, AlertForecastUse.None },
        { All(Forecast, Low), AlertForecastUse.Required },
        { Any(Forecast, Low), AlertForecastUse.Partly },
        { Any(Forecast, Forecast), AlertForecastUse.Required },
        { Any(All(Forecast, Low), Low), AlertForecastUse.Partly },
        { All(Any(Forecast, Forecast), Low), AlertForecastUse.Required },
        { All(Any(Forecast, Low), Low), AlertForecastUse.Partly },
        { All(Not(Forecast), Low), AlertForecastUse.Required },
        { Any(Sustained(Forecast), Forecast), AlertForecastUse.Required },
        { Any(Sustained(Forecast), Low), AlertForecastUse.Partly },
        { All(Low, Low), AlertForecastUse.None },
        { Not(Low), AlertForecastUse.None },
        { Sustained(Low), AlertForecastUse.None },
        { Not(All(Forecast, Low)), AlertForecastUse.Partly },
        { Not(All(Forecast)), AlertForecastUse.Required },
        { Not(Any(Forecast, Low)), AlertForecastUse.Required },
        { Not(Not(Forecast)), AlertForecastUse.Required },
        { Not(All(Forecast, Forecast)), AlertForecastUse.Required },
        { Not(Any(Low, Low)), AlertForecastUse.None },
        { Not(Sustained(Any(Forecast, Low))), AlertForecastUse.Partly },
        { Any(), AlertForecastUse.None },
    };

    [NativeTheory]
    [MemberData(nameof(Trees))]
    public void A_tree_needs_the_forecast_as_its_conditions_combine(string node, AlertForecastUse use)
    {
        RuleForecastUse.OfNode(node).Should().Be(use);
    }

    [NativeTheory]
    [MemberData(nameof(Trees))]
    public void A_rule_with_that_body_is_classed_the_same(string node, AlertForecastUse use)
    {
        var (type, body) = AsRuleBody(node);
        var rule = new AlertRuleSnapshot(Guid.Empty, Guid.Empty, "rule", type, body, AlertRuleSeverity.Critical, "{}", 0, false, null);

        RuleForecastUse.Of(rule).Should().Be(use);
    }

    [NativeFact]
    public void A_rule_that_reads_the_forecast_only_to_close_its_alert_still_fires()
    {
        var rule = new AlertRuleSnapshot(
            Guid.Empty, Guid.Empty, "rule", AlertConditionType.Threshold, """{"schema_version": 2, "operator": "<", "value": 54}""",
            AlertRuleSeverity.Critical, "{}", 0, AutoResolveEnabled: true,
            AutoResolveParams: """{"schema_version": 2, "type": "predicted", "predicted": {"operator": ">", "value": 90, "within_minutes": 30}}""");

        RuleForecastUse.Of(rule).Should().Be(AlertForecastUse.Partly);
    }

    [NativeFact]
    public void A_not_over_a_wait_on_the_forecast_is_required_because_the_wait_is_never_false_while_the_forecast_is_unknown()
    {
        RuleForecastUse.OfNode(Not(Sustained(Forecast))).Should().Be(AlertForecastUse.Required);
    }

    [NativeFact]
    public void A_node_whose_payload_names_the_schema_is_read_as_one_that_does_not()
    {
        RuleForecastUse.OfNode(Forecast.Replace("\"operator\"", "\"schema_version\": 2, \"operator\""))
            .Should().Be(AlertForecastUse.Required);
    }

    [NativeTheory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{"type": 3}""")]
    [InlineData("""{"type": "no_such_condition", "no_such_condition": {}}""")]
    [InlineData("""{"type": "predicted"}""")]
    [InlineData("""{"type": "predicted", "type": "predicted", "predicted": {}}""")]
    public void A_node_that_is_not_a_condition_needs_nothing(string node)
    {
        RuleForecastUse.OfNode(node).Should().Be(AlertForecastUse.None);
    }

    private static (AlertConditionType Type, string Body) AsRuleBody(string node)
    {
        var parsed = System.Text.Json.Nodes.JsonNode.Parse(node)!.AsObject();
        var wire = parsed["type"]!.GetValue<string>();
        var body = parsed[wire]!.AsObject();
        body.Insert(0, ConditionSchema.Property, ConditionSchema.Version);
        var type = EnumWireNames<AlertConditionType>.Parse(wire)!.Value;
        return (type, body.ToJsonString());
    }
}
