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
    /// Whether a rule has a condition on low glucose, whatever its class. Never throws: false when the
    /// engine cannot tell.
    /// </summary>
    bool HasLowCondition(AlertConditionType conditionType, string conditionParamsJson);
}

public static class RuleScopeClassifierExtensions
{
    /// <summary>
    /// Whether a rule of the stored class <paramref name="scope"/> alerts for low glucose, which its warnings
    /// and its delivery through Nocturne Relay depend on. An <see cref="RuleScopeClass.Undirected"/> rule can:
    /// "below 70, or a fast fall" has that class so that a mute of lows leaves it on.
    /// </summary>
    public static bool AlertsOnLow(
        this IRuleScopeClassifier classifier, RuleScopeClass scope, AlertConditionType conditionType, string conditionParamsJson) =>
        scope is RuleScopeClass.Low or RuleScopeClass.Composite
        || (scope == RuleScopeClass.Undirected && classifier.HasLowCondition(conditionType, conditionParamsJson));

    /// <inheritdoc cref="AlertsOnLow(IRuleScopeClassifier, RuleScopeClass, AlertConditionType, string)"/>
    public static bool AlertsOnLow(this IRuleScopeClassifier classifier, AlertRuleSnapshot rule) =>
        classifier.AlertsOnLow(rule.ScopeClass, rule.ConditionType, rule.ConditionParams);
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
    public bool HasLowCondition(AlertConditionType conditionType, string conditionParamsJson)
    {
        try
        {
            return RustAlertEngine.AlertsOnLow(Request(conditionType, conditionParamsJson));
        }
        catch (Exception ex) when (ex is RustAlertEngineException or JsonException)
        {
            _logger.LogWarning(ex, "Could not tell whether a {ConditionType} rule has a condition on low glucose", conditionType);
            return false;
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
