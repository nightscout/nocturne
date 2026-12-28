using System.Text.Json;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts.Engines;

/// <summary>One leaf of a rule's condition tree as the engine reads it.</summary>
/// <param name="Kind">The leaf's kind, or null for one this host does not know.</param>
/// <param name="Params">The operands the engine decoded, or JSON null when there are none.</param>
/// <param name="Path">The leaf's condition path (docs/alerts/engine-semantics.md §2.3).</param>
internal readonly record struct ConditionLeaf(AlertConditionType? Kind, JsonElement Params, string Path = "")
{
    /// <summary>The operand <paramref name="name"/> as a GUID, or null when absent or not one.</summary>
    public Guid? GuidParam(string name) =>
        StringParam(name) is { } text && Guid.TryParse(text, out var id) ? id : null;

    /// <summary>The member of <typeparamref name="TEnum"/> whose name is exactly the operand <paramref name="name"/>.</summary>
    public TEnum? EnumParam<TEnum>(string name) where TEnum : struct, Enum
    {
        var text = StringParam(name);
        foreach (var value in Enum.GetValues<TEnum>())
        {
            if (value.ToString() == text)
                return value;
        }
        return null;
    }

    /// <summary>The fact the leaf's limit names (<c>value_from.fact</c>), or null when its limit is a number.</summary>
    public AlertLimitFact? LimitFact()
    {
        if (Params.ValueKind != JsonValueKind.Object
            || !Params.TryGetProperty("value_from", out var reference)
            || reference.ValueKind != JsonValueKind.Object
            || !reference.TryGetProperty("fact", out var fact)
            || fact.ValueKind != JsonValueKind.String)
            return null;
        return fact.GetString() switch
        {
            "latest_glucose" => AlertLimitFact.LatestGlucose,
            "target_low" => AlertLimitFact.TargetLow,
            "target_high" => AlertLimitFact.TargetHigh,
            _ => null,
        };
    }

    /// <summary>The operand <paramref name="name"/> when it is a string.</summary>
    public string? StringParam(string name) =>
        Params.ValueKind == JsonValueKind.Object
        && Params.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>
/// A rule's condition trees read through the engine (<c>describe</c> and
/// <c>references_wall_clock</c>), so the host never parses a condition itself: what it finds in a
/// tree is what evaluation reads.
/// </summary>
/// <remarks>
/// A body that is not JSON goes to the engine as a JSON string, as replay sends it. It has no
/// leaves, like any body the engine cannot read, and live evaluation fails such a rule outright.
/// An auto-resolve tree that is not JSON, or that the engine cannot evaluate, has no leaves.
/// <para>
/// Every evaluation pass reads every rule's leaves, twice (<see cref="RuleReferenceResolver"/> and
/// <see cref="RuleDataNeeds"/>), so a description is kept per condition, keyed by the columns it
/// was read from (<see cref="RuleTextCache{TKey,TValue}"/>).
/// </para>
/// </remarks>
internal static class RuleTrees
{
    private static readonly RuleTextCache<DescriptionKey, Description> Descriptions = new(k => k.Length);

    private static readonly RuleTextCache<NextChangeKey, bool> NextChangeVerdicts = new(k => k.Conditions.Length);

    private static readonly RuleTextCache<NextChangeKey, bool> FollowsRangeVerdicts = new(k => k.Conditions.Length);

    private static readonly RuleTextCache<DescriptionKey, IReadOnlyList<string>> FactsRead = new(k => k.Length);

    /// <summary>
    /// The leaves of the rule's body in pre-order, then those of its auto-resolve tree when
    /// <paramref name="includeAutoResolve"/> and auto-resolve is enabled.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlyList<ConditionLeaf> Leaves(AlertRuleSnapshot rule, bool includeAutoResolve)
    {
        var description = Describe(
            rule.ConditionType, rule.ConditionParams, rule.AutoResolveEnabled ? rule.AutoResolveParams : null);
        return includeAutoResolve ? description.All : description.Body;
    }

    /// <summary>The leaves of a body stored as <paramref name="conditionParams"/>.</summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlyList<ConditionLeaf> Leaves(AlertConditionType type, string conditionParams) =>
        Describe(type, conditionParams, null).Body;

    /// <summary>The leaves of the auto-resolve tree <paramref name="autoResolveParams"/>, null for none.</summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlyList<ConditionLeaf> AutoResolveLeaves(string? autoResolveParams) =>
        string.IsNullOrWhiteSpace(autoResolveParams)
            ? []
            : Describe(AlertConditionType.Composite, "{}", autoResolveParams).All;

    /// <summary>The leaves of the smart-snooze list <paramref name="conditions"/>, under its reserved root.</summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlyList<ConditionLeaf> SnoozeLeaves(JsonElement conditions)
    {
        var root = AlertConditionTypeNames.ToWireString(AlertConditionType.Composite);
        return [.. Leaves(AlertConditionType.Composite, SmartSnoozeConditions.AndBody(conditions))
            .Select(leaf => leaf with { Path = AlertConditionTypeNames.SnoozePathRoot + leaf.Path[root.Length..] })];
    }

    /// <summary>The leaves of a body, then those of <paramref name="autoResolveParams"/>, enabled or not.</summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlyList<ConditionLeaf> Leaves(
        AlertConditionType type, string conditionParams, string? autoResolveParams) =>
        Describe(type, conditionParams, autoResolveParams).All;

    /// <summary>
    /// Whether the body stored as <paramref name="conditionParams"/> cannot be true while every leaf of
    /// <paramref name="kind"/> is unknown.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static bool BodyNeeds(AlertConditionType type, string conditionParams, AlertConditionType kind) =>
        BodyNeeds(type, conditionParams, leaf => leaf.Kind == kind);

    /// <summary>As <see cref="BodyNeeds(AlertConditionType, string, AlertConditionType)"/>, for the leaves <paramref name="unknown"/> picks.</summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static bool BodyNeeds(AlertConditionType type, string conditionParams, Func<ConditionLeaf, bool> unknown) =>
        Describe(type, conditionParams, null).Tree is { } tree && Needs(tree, unknown).True;

    /// <summary>The rule ids the <c>alert_state</c> leaves among <paramref name="leaves"/> name.</summary>
    public static IEnumerable<Guid> AlertStateTargets(IEnumerable<ConditionLeaf> leaves) =>
        leaves.Where(leaf => leaf.Kind == AlertConditionType.AlertState)
            .Select(leaf => leaf.GuidParam("alert_id"))
            .OfType<Guid>();

    /// <summary>
    /// Whether the rule must also be evaluated on the wall clock (docs/alerts/engine-semantics.md §5.1).
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static bool ReferencesWallClock(AlertRuleSnapshot rule) =>
        RustAlertEngine.ReferencesWallClock(ConditionsRequest(rule));

    /// <summary>
    /// The context facts the rule reads (docs/alerts/engine-semantics.md §5.2), by wire name. Kept per
    /// condition, as descriptions are.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static IReadOnlyList<string> Reads(AlertRuleSnapshot rule)
    {
        var key = new DescriptionKey(
            rule.ConditionType, rule.ConditionParams, rule.AutoResolveEnabled ? rule.AutoResolveParams : null);
        if (FactsRead.TryGetValue(key, out var kept))
            return kept;

        var reads = RustAlertEngine.RuleReads(ConditionsRequest(rule));
        FactsRead.Keep(key, reads);
        return reads;
    }

    /// <summary>
    /// Whether the rule references the wall clock and every fact it reads is one the sweep may wait
    /// for (<see cref="ContextFactWrites.SweepMayWaitFor"/>), so between its evaluations only the
    /// clock moves it, and its last evaluation's next change (docs/alerts/engine-semantics.md §5.3) is
    /// the earliest instant one can differ. Kept per condition, as descriptions are.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static bool WaitsForNextChange(AlertRuleSnapshot rule)
    {
        var key = new NextChangeKey(
            new DescriptionKey(
                rule.ConditionType, rule.ConditionParams, rule.AutoResolveEnabled ? rule.AutoResolveParams : null),
            rule.OnUnknown);
        if (NextChangeVerdicts.TryGetValue(key, out var kept))
            return kept;

        var waits = RustAlertEngine.ReferencesWallClock(ConditionsRequest(rule))
                    && Reads(rule).All(ContextFactWrites.SweepMayWaitFor);
        NextChangeVerdicts.Keep(key, waits);
        return waits;
    }

    /// <summary>
    /// Whether the rule reads the target range and is not evaluated on the wall clock, so the sweep
    /// evaluates it only where the range can have moved (docs/alerts/engine-semantics.md §5.1). Kept per condition, as descriptions are.
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static bool FollowsTargetRange(AlertRuleSnapshot rule)
    {
        if (!Reads(rule).Contains(ContextFactWrites.TargetRange))
            return false;

        var key = new NextChangeKey(
            new DescriptionKey(
                rule.ConditionType, rule.ConditionParams, rule.AutoResolveEnabled ? rule.AutoResolveParams : null),
            rule.OnUnknown);
        if (FollowsRangeVerdicts.TryGetValue(key, out var kept))
            return kept;

        var follows = !ReferencesWallClock(rule);
        FollowsRangeVerdicts.Keep(key, follows);
        return follows;
    }

    /// <summary>
    /// Whether the rule reads the uploader's battery and is not evaluated on the wall clock, so the sweep
    /// evaluates it where the level stops being recent (docs/alerts/engine-semantics.md §5.1).
    /// </summary>
    /// <exception cref="RustAlertEngineException">The engine rejected the request.</exception>
    public static bool FollowsUploaderBattery(AlertRuleSnapshot rule) =>
        Reads(rule).Contains(ContextFactWrites.Uploader) && !ReferencesWallClock(rule);

    private static RustRuleConditionsRequest ConditionsRequest(AlertRuleSnapshot rule) => new()
    {
        ConditionType = AlertConditionTypeNames.ToWireString(rule.ConditionType),
        ConditionParams = Body(rule.ConditionType, rule.ConditionParams),
        AutoResolveEnabled = rule.AutoResolveEnabled,
        AutoResolveParams = rule.AutoResolveEnabled ? AutoResolve(rule.AutoResolveParams) : null,
        OnUnknown = rule.OnUnknown,
    };

    /// <summary>
    /// The body as replay sends it: a body that is not JSON goes as a JSON string, which the engine
    /// cannot read as a payload.
    /// </summary>
    public static JsonElement Body(AlertConditionType type, string conditionParams)
    {
        try
        {
            return RustEnvelopeMapper.ParseJson(conditionParams);
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(conditionParams);
        }
    }

    /// <summary>The auto-resolve tree as evaluation sends it, or null when it is blank or not JSON.</summary>
    public static JsonElement? AutoResolve(string? autoResolveParams)
    {
        if (string.IsNullOrWhiteSpace(autoResolveParams))
            return null;
        try
        {
            return RustEnvelopeMapper.ParseJson(autoResolveParams);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Drops every kept description, fact set and next-change verdict.</summary>
    internal static void ClearCache()
    {
        Descriptions.Clear();
        NextChangeVerdicts.Clear();
        FollowsRangeVerdicts.Clear();
        FactsRead.Clear();
    }

    /// <param name="type">The condition type <paramref name="conditionParams"/> is stored for.</param>
    /// <param name="conditionParams">The rule's body as stored.</param>
    /// <param name="autoResolveParams">The auto-resolve tree to describe too, or null for none.</param>
    private static Description Describe(AlertConditionType type, string conditionParams, string? autoResolveParams)
    {
        var key = new DescriptionKey(type, conditionParams, autoResolveParams);
        if (Descriptions.TryGetValue(key, out var kept))
            return kept;

        var response = RustAlertEngine.Describe(new RustDescribeRequest
        {
            ConditionType = AlertConditionTypeNames.ToWireString(type),
            ConditionParams = Body(type, conditionParams),
            AutoResolveParams = AutoResolve(autoResolveParams),
        });
        var body = new List<ConditionLeaf>();
        JsonElement? bodyTree = null;
        if (response.Tree is { ValueKind: JsonValueKind.Object } tree)
        {
            bodyTree = tree.Clone();
            Collect(tree, body);
        }
        var all = new List<ConditionLeaf>(body);
        if (response.AutoResolveTree is { ValueKind: JsonValueKind.Object } autoResolveTree)
            Collect(autoResolveTree, all);

        var description = new Description(body, all, bodyTree);
        Descriptions.Keep(key, description);
        return description;
    }

    private static void Collect(JsonElement node, List<ConditionLeaf> leaves)
    {
        if (node.ValueKind != JsonValueKind.Object)
            return;

        if (LeafOf(node) is { } leaf)
        {
            leaves.Add(leaf);
            return;
        }

        if (node.TryGetProperty("conditions", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
                Collect(child, leaves);
        }
        if (node.TryGetProperty("child", out var only))
            Collect(only, leaves);
    }

    /// <summary>The leaf <paramref name="node"/> is, or null for a container.</summary>
    private static ConditionLeaf? LeafOf(JsonElement node)
    {
        if (!node.TryGetProperty("leaf_id", out _))
            return null;
        var kind = node.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
            ? AlertConditionTypeNames.FromWireString(k.GetString()!)
            : null;
        var operands = node.TryGetProperty("params", out var p) ? p.Clone() : default;
        var path = node.TryGetProperty("path", out var at) && at.ValueKind == JsonValueKind.String ? at.GetString()! : "";
        return new ConditionLeaf(kind, operands, path);
    }

    /// <summary>
    /// Whether <paramref name="node"/> cannot be true (<c>True</c>), and whether it cannot be false
    /// (<c>False</c>), while every leaf <paramref name="unknown"/> picks is unknown. The engine evaluates in three
    /// values, so an unknown leaf leaves a node unknown unless the other conditions decide it, and a "not"
    /// swaps the two.
    /// </summary>
    /// <param name="node">A node of a <c>describe</c> tree.</param>
    /// <param name="unknown">Whether a leaf is unknown.</param>
    private static (bool True, bool False) Needs(JsonElement node, Func<ConditionLeaf, bool> unknown)
    {
        if (LeafOf(node) is { } leaf)
        {
            var needs = unknown(leaf);
            return (needs, needs);
        }
        var type = node.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (node.TryGetProperty("child", out var only))
        {
            if (only.ValueKind != JsonValueKind.Object)
                return (false, false);
            var child = Needs(only, unknown);
            return type switch
            {
                "not" => (child.False, child.True),
                // A wait is also false while its condition is true but not yet for long enough.
                "sustained" => (child.True, child.False && child.True),
                _ => (false, false),
            };
        }
        if (!node.TryGetProperty("conditions", out var children) || children.ValueKind != JsonValueKind.Array)
            return (false, false);
        var conditions = children.EnumerateArray()
            .Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => Needs(c, unknown))
            .ToList();
        var op = node.TryGetProperty("operator", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
        return op switch
        {
            "and" => (conditions.Any(c => c.True), conditions.Count > 0 && conditions.All(c => c.False)),
            "or" => (conditions.Count > 0 && conditions.All(c => c.True), conditions.Any(c => c.False)),
            _ => (false, false),
        };
    }

    private readonly record struct DescriptionKey(
        AlertConditionType Type, string ConditionParams, string? AutoResolveParams)
    {
        public int Length => ConditionParams.Length + (AutoResolveParams?.Length ?? 0);
    }

    /// <summary>A rule's <c>on_unknown</c> decides whether it is wall-clock, so it keys the verdict.</summary>
    private readonly record struct NextChangeKey(DescriptionKey Conditions, string OnUnknown);

    /// <param name="Body">The body's leaves.</param>
    /// <param name="All">The body's leaves, then the auto-resolve tree's.</param>
    /// <param name="Tree">The body's <c>describe</c> tree, or null when the engine cannot read the body.</param>
    private sealed record Description(IReadOnlyList<ConditionLeaf> Body, IReadOnlyList<ConditionLeaf> All, JsonElement? Tree);
}
