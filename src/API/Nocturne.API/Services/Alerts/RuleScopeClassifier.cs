using System.Text.Json;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Derives a rule's <see cref="RuleScopeClass"/> for scoped Do Not Disturb (ADR 0004)
/// from its condition type + params, by delegating to the shared Rust engine's
/// <c>classify</c> (the crate owns the directional-leaf tree walk so the rule never
/// drifts from how it is evaluated). Computed on rule create/update and recomputed
/// for stored rules by <see cref="RuleScopeClassBackfillJob"/>.
/// </summary>
public interface IRuleScopeClassifier
{
    /// <summary>
    /// Classifies a rule from its stored <c>condition_type</c> + <c>condition_params</c>.
    /// Never throws: params that are not JSON, or an engine failure, fall back to
    /// <see cref="RuleScopeClass.Undirected"/> (all-only), the safe default that never lets a
    /// scoped <c>lows</c>/<c>highs</c> mute wrongly silence a rule.
    /// </summary>
    RuleScopeClass Classify(AlertConditionType conditionType, string conditionParamsJson);

    /// <summary>
    /// What a rule has conditions on, whatever its class. Never throws: <see cref="RuleAlertsOn.None"/> when
    /// the engine cannot tell.
    /// </summary>
    RuleAlertsOn AlertsOn(AlertConditionType conditionType, string conditionParamsJson);
}

/// <summary>What a rule has conditions on (docs/alerts/engine-semantics.md §3, what a rule alerts on).</summary>
[Flags]
public enum RuleAlertsOn
{
    None = 0,
    Low = 1,
    High = 2,
    Fall = 4,
    Rise = 8,
}

public static class RuleScopeClassifierExtensions
{
    /// <summary>
    /// Whether a rule counts as an alert for low glucose. A rule of the class <see cref="RuleScopeClass.Low"/>
    /// has a condition on it, so it counts when the engine cannot tell.
    /// </summary>
    public static bool AlertsOnLow(
        this IRuleScopeClassifier classifier, RuleScopeClass scope, AlertConditionType conditionType, string conditionParamsJson) =>
        scope == RuleScopeClass.Low
        || classifier.AlertsOn(conditionType, conditionParamsJson).HasFlag(RuleAlertsOn.Low);

    /// <inheritdoc cref="AlertsOnLow(IRuleScopeClassifier, RuleScopeClass, AlertConditionType, string)"/>
    public static bool AlertsOnLow(this IRuleScopeClassifier classifier, AlertRuleSnapshot rule) =>
        classifier.AlertsOnLow(rule.ScopeClass, rule.ConditionType, rule.ConditionParams);

    /// <summary>
    /// Those of the mutes <paramref name="used"/> that leave <paramref name="rule"/> on although it has a
    /// condition on their side.
    /// </summary>
    public static IReadOnlyList<DndScope> MutesThatLeaveOn(
        this IRuleScopeClassifier classifier, AlertRuleSnapshot rule, IReadOnlyCollection<DndScope> used)
    {
        if (used.Count == 0)
            return [];
        var on = classifier.AlertsOn(rule.ConditionType, rule.ConditionParams);
        return
        [
            .. used.Where(mute => !DndSuppressionGate.Covers(mute, rule.ScopeClass) && mute switch
            {
                DndScope.Lows => (on & (RuleAlertsOn.Low | RuleAlertsOn.Fall)) != 0,
                DndScope.Highs => (on & (RuleAlertsOn.High | RuleAlertsOn.Rise)) != 0,
                _ => false,
            }).Order(),
        ];
    }
}

/// <inheritdoc />
public sealed class RuleScopeClassifier : IRuleScopeClassifier
{
    private static readonly JsonElement EmptyParams = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly ILogger<RuleScopeClassifier> _logger;

    public RuleScopeClassifier(ILogger<RuleScopeClassifier> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public RuleScopeClass Classify(AlertConditionType conditionType, string conditionParamsJson)
    {
        try
        {
            var wire = RustAlertEngine.Classify(Request(conditionType, conditionParamsJson));
            var scopeClass = RuleScopeClassNames.FromWireString(wire);
            if (scopeClass is null)
                return Fallback(conditionType, $"engine returned unknown scope_class '{wire}'");

            return scopeClass.Value;
        }
        catch (Exception ex) when (ex is RustAlertEngineException or JsonException)
        {
            return Fallback(conditionType, ex.Message, ex);
        }
    }

    /// <inheritdoc />
    public RuleAlertsOn AlertsOn(AlertConditionType conditionType, string conditionParamsJson)
    {
        try
        {
            return RustAlertEngine.AlertsOn(Request(conditionType, conditionParamsJson)).Aggregate(
                RuleAlertsOn.None,
                (on, name) => on | name switch
                {
                    "low" => RuleAlertsOn.Low,
                    "high" => RuleAlertsOn.High,
                    "fall" => RuleAlertsOn.Fall,
                    "rise" => RuleAlertsOn.Rise,
                    _ => RuleAlertsOn.None,
                });
        }
        catch (Exception ex) when (ex is RustAlertEngineException or JsonException)
        {
            _logger.LogWarning(ex, "Could not tell what a {ConditionType} rule has conditions on", conditionType);
            return RuleAlertsOn.None;
        }
    }

    private static RustClassifyRequest Request(AlertConditionType conditionType, string conditionParamsJson) => new()
    {
        ConditionType = AlertConditionTypeNames.ToWireString(conditionType),
        ConditionParams = ParseParams(conditionParamsJson),
    };

    /// <summary>
    /// Parses the stored params into a <see cref="JsonElement"/>. Empty/blank params map
    /// to <c>{}</c>; the crate's <c>classify</c> treats any payload-less rule as undirected,
    /// so this stays faithful without a special case.
    /// </summary>
    private static JsonElement ParseParams(string conditionParamsJson)
    {
        if (string.IsNullOrWhiteSpace(conditionParamsJson))
            return EmptyParams;

        using var doc = JsonDocument.Parse(conditionParamsJson);
        return doc.RootElement.Clone();
    }

    private RuleScopeClass Fallback(AlertConditionType conditionType, string reason, Exception? ex = null)
    {
        _logger.LogWarning(
            ex,
            "Scope-class classification failed for {ConditionType} rule ({Reason}); defaulting to Undirected (all-only)",
            conditionType,
            reason);
        return RuleScopeClass.Undirected;
    }
}
