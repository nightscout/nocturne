using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Services.Alerts.Engines;

/// <summary>
/// A refused forecast reaches the engine as no predictions; a rule's other conditions still decide.
/// </summary>
public class RefusedForecastEvaluationTests
{
    private static readonly DateTime Now = new(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);

    private static RustRuleResult Evaluate(AlertConditionType type, string conditionParams, decimal latest) =>
        RustAlertEngine.GetRuleResult(RustAlertEngine.Evaluate(
            RustEnvelopeMapper.BuildRule(new AlertRule
            {
                Id = Guid.Parse("00000000-0000-0000-0000-0000000000bb"),
                ConditionType = type,
                ConditionParams = conditionParams,
            }),
            RustEnvelopeMapper.BuildContext(new SensorContext
            {
                LatestValue = latest,
                LatestTimestamp = Now.AddMinutes(-1),
                TrendRate = 0m,
                LastReadingAt = Now.AddMinutes(-1),
                Predictions = [],
            }),
            Now));

    private const string ForecastOrLow =
        """{"schema_version": 2, "operator": "or", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 54}}]}""";

    [NativeFact]
    public void A_composite_rule_fires_on_its_other_condition()
    {
        var result = Evaluate(AlertConditionType.Composite, ForecastOrLow, latest: 50);

        result.Unknown.Should().BeFalse();
        result.Root.Should().BeTrue();
    }

    [NativeFact]
    public void A_composite_rule_whose_and_needs_the_forecast_does_not_fire()
    {
        var result = Evaluate(
            AlertConditionType.Composite,
            """{"schema_version": 2, "operator": "and", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 120}}]}""",
            latest: 50);

        result.Unknown.Should().BeTrue();
    }

    private const string ForecastAndHigh =
        """{"type": "composite", "composite": {"operator": "and", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 120}}]}}""";

    private const string ForecastOrHigh =
        """{"type": "composite", "composite": {"operator": "or", "conditions": [{"type": "predicted", "predicted": {"operator": "<", "value": 70, "within_minutes": 30}}, {"type": "threshold", "threshold": {"operator": "<", "value": 120}}]}}""";

    [NativeFact]
    public void A_not_over_an_and_with_the_forecast_fires_when_its_other_condition_is_false()
    {
        var result = Evaluate(AlertConditionType.Not, $$"""{"schema_version": 2, "child": {{ForecastAndHigh}}}""", latest: 150);

        result.Unknown.Should().BeFalse();
        result.Root.Should().BeTrue();
    }

    [NativeFact]
    public void A_not_over_an_or_with_the_forecast_does_not_fire()
    {
        var result = Evaluate(AlertConditionType.Not, $$"""{"schema_version": 2, "child": {{ForecastOrHigh}}}""", latest: 150);

        result.Unknown.Should().BeTrue();
    }

    [NativeFact]
    public void A_rule_of_only_the_forecast_is_unknown()
    {
        var result = Evaluate(
            AlertConditionType.Predicted,
            """{"schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30}""",
            latest: 50);

        result.Unknown.Should().BeTrue();
    }
}
