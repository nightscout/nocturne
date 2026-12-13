using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// How much of a rule needs the glucose forecast (<c>predicted</c> leaves), read off the trees the
/// engine describes (<see cref="RuleTrees"/>).
/// </summary>
internal static class RuleForecastUse
{
    /// <summary>
    /// <see cref="AlertForecastUse.Required"/> when the body cannot be true without the forecast,
    /// <see cref="AlertForecastUse.Partly"/> when the body, the auto-resolve tree or a smart-snooze
    /// condition reads it otherwise.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static AlertForecastUse Of(AlertRuleSnapshot rule)
    {
        if (RuleTrees.BodyNeeds(rule.ConditionType, rule.ConditionParams, AlertConditionType.Predicted))
            return AlertForecastUse.Required;
        var snooze = SmartSnoozeConditions.StoredConditions(rule.ClientConfiguration) is { } conditions
                     && conditions.GetArrayLength() > 0
            ? RuleTrees.Leaves(AlertConditionType.Composite, SmartSnoozeConditions.AndBody(conditions))
            : [];
        return RuleTrees.Leaves(rule, includeAutoResolve: true).Concat(snooze).Any(ReadsForecast)
            ? AlertForecastUse.Partly
            : AlertForecastUse.None;
    }

    /// <summary>As <see cref="Of(AlertRuleSnapshot)"/>, for a body alone stored as <paramref name="conditionParams"/>.</summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static AlertForecastUse OfBody(AlertConditionType type, string conditionParams) =>
        RuleTrees.BodyNeeds(type, conditionParams, AlertConditionType.Predicted) ? AlertForecastUse.Required
        : RuleTrees.Leaves(type, conditionParams).Any(ReadsForecast) ? AlertForecastUse.Partly
        : AlertForecastUse.None;

    /// <summary>
    /// As <see cref="OfBody"/>, for <paramref name="nodeJson"/> a condition node as the rule editor holds
    /// one (<c>{"type": t, t: payload}</c>); <see cref="AlertForecastUse.None"/> when it is not one, or
    /// the engine cannot read it.
    /// </summary>
    public static AlertForecastUse OfNode(string nodeJson)
    {
        try
        {
            if (JsonNode.Parse(nodeJson) is not JsonObject node
                || node["type"] is not JsonValue name
                || !name.TryGetValue<string>(out var wire)
                || AlertConditionTypeNames.FromWireString(wire) is not { } type
                || node[wire] is not JsonObject payload)
                return AlertForecastUse.None;
            return OfBody(type, ConditionSchema.Stamp((JsonObject)payload.DeepClone()).ToJsonString());
        }
        catch (JsonException)
        {
            return AlertForecastUse.None;
        }
        catch (ArgumentException)
        {
            // A name given twice in one object, which the node model refuses when it is read.
            return AlertForecastUse.None;
        }
        catch (RustAlertEngineException)
        {
            return AlertForecastUse.None;
        }
    }

    private static bool ReadsForecast(ConditionLeaf leaf) => leaf.Kind == AlertConditionType.Predicted;
}
