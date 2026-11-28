using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The <c>conditions</c> list of a rule's <c>client_configuration.snooze</c> section, as the host
/// evaluates it when the engine asks (docs/alerts/engine-semantics.md §6.5). The rest of the snooze
/// policy, and whether the list is configured at all, is the engine's to read
/// (<c>RustAlertEngine.SnoozePolicy</c>).
/// </summary>
internal static class SmartSnoozeConditions
{
    /// <summary>
    /// <paramref name="conditions"/> as the one node the sweep evaluates: <c>composite{and}</c>,
    /// named as <see cref="AndBody"/> names its body.
    /// </summary>
    public static JsonElement ConditionTree(JsonElement conditions)
    {
        var (current, children) = Composed(conditions);
        var node = new JsonObject
        {
            ["type"] = "composite",
            ["composite"] = new JsonObject { ["operator"] = "and", ["conditions"] = children },
        };
        return JsonSerializer.SerializeToElement(current ? ConditionSchema.Stamp(node) : node);
    }

    private const string SectionProperty = "snooze";
    private const string ConditionsProperty = "conditions";

    /// <summary>
    /// The stored list as written, whether or not smart snooze is on. Null when there is none or
    /// the JSON is unreadable.
    /// </summary>
    public static JsonElement? StoredConditions(string? clientConfiguration)
    {
        if (string.IsNullOrWhiteSpace(clientConfiguration))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(clientConfiguration);
            return Section(doc.RootElement) is { } snooze && ConditionList(snooze) is { } conditions
                ? conditions.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether two <see cref="StoredConditions"/> lists are the same tree
    /// (<see cref="ConditionTreeEquality"/>). A rule edit that changes them prunes the rule's
    /// timers (<see cref="AlertRuleRearm.SaveAndPruneAsync"/>), and a snooze evaluation of the old
    /// list is then dropped.
    /// </summary>
    public static bool SameConditions(JsonElement? stored, JsonElement? other) =>
        ConditionTreeEquality.Same(stored?.GetRawText(), other?.GetRawText());

    /// <summary>
    /// The payload-only body of the <c>composite{and}</c> <paramref name="conditions"/> evaluate as.
    /// Each stored condition names its <see cref="ConditionSchema"/> at its own root; the composite
    /// names it when every one does, and its children drop the name, which no node below a root
    /// carries. One that does not name it leaves the composite naming none, so the engine reads it
    /// as <c>unsupported_schema</c>. The engine's own <c>validate::snooze_tree</c> composes them
    /// the same way.
    /// </summary>
    public static string AndBody(JsonElement conditions)
    {
        var (current, children) = Composed(conditions);
        var body = new JsonObject { ["operator"] = "and", ["conditions"] = children };
        return (current ? ConditionSchema.Stamp(body) : body).ToJsonString();
    }

    private static (bool Current, JsonArray Children) Composed(JsonElement conditions)
    {
        var current = true;
        var children = new JsonArray();
        foreach (var condition in conditions.EnumerateArray())
        {
            current &= ConditionSchema.Names(condition);
            var child = JsonNode.Parse(condition.GetRawText());
            children.Add(child is JsonObject node ? ConditionSchema.Unstamp(node) : child);
        }
        return (current, children);
    }

    private static JsonElement? Section(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(SectionProperty, out var snooze)
        && snooze.ValueKind == JsonValueKind.Object
            ? snooze
            : null;

    private static JsonElement? ConditionList(JsonElement snooze) =>
        snooze.TryGetProperty(ConditionsProperty, out var conditions)
        && conditions.ValueKind == JsonValueKind.Array
            ? conditions
            : null;
}
