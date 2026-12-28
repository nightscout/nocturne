using System.Text.Json;
using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.Core.Alerts.Native;
using Xunit;

namespace Nocturne.Alerts.Native.Tests;

/// <summary>
/// Parity for scope-class classification (scoped Do Not Disturb, ADR 0004): the
/// C# FFI path (<see cref="RustAlertEngine.Classify"/> → envelope → native
/// <c>nocturne_alerts_classify</c>) must reproduce the crate's
/// <c>classify</c> matrix byte-for-byte. The cases mirror the Rust unit tests in
/// <c>crates/nocturne-alerts-core/src/classify.rs</c> so the directional-leaf
/// contract can never drift between the host wire shape and the crate.
/// </summary>
public class ClassifyParityTests
{
    public static TheoryData<string, string, string> Cases() => new()
    {
        // condition_type, condition_params (payload-only), expected scope_class
        { "threshold", """{ "schema_version": 2, "operator": "<", "value": 70 }""", "low" },
        { "threshold", """{ "schema_version": 2, "operator": ">", "value": 250 }""", "high" },
        { "rate_of_change", """{ "schema_version": 2, "operator": "<=", "value": -2 }""", "undirected" },
        { "rate_of_change", """{ "schema_version": 2, "operator": ">=", "value": 2 }""", "undirected" },
        { "predicted", """{ "schema_version": 2, "operator": "<", "value": 70, "within_minutes": 15 }""", "low" },
        { "predicted", """{ "schema_version": 2, "operator": ">=", "value": 250, "within_minutes": 15 }""", "high" },
        { "predicted", """{ "schema_version": 2, "operator": "==", "value": 100, "within_minutes": 15 }""", "undirected" },
        { "glucose_bucket", """{ "schema_version": 2, "buckets": ["very_low", "low"] }""", "low" },
        { "glucose_bucket", """{ "schema_version": 2, "buckets": ["high", "very_high"] }""", "high" },
        { "glucose_bucket", """{ "schema_version": 2, "buckets": ["very_low", "very_high"] }""", "composite" },
        { "glucose_bucket", """{ "schema_version": 2, "buckets": ["tight_range", "in_range"] }""", "undirected" },
        { "glucose_extreme", """{ "schema_version": 2, "of": "min", "operator": "<", "value": 70, "window_minutes": 30 }""", "low" },
        { "glucose_extreme", """{ "schema_version": 2, "of": "max", "operator": ">=", "value": 250, "window_minutes": 30 }""", "high" },
        { "glucose_extreme", """{ "schema_version": 2, "of": "min", "operator": ">", "value": 70, "window_minutes": 30 }""", "undirected" },
        { "glucose_count", """{ "schema_version": 2, "reading": { "operator": "<", "value": 70 }, "window_minutes": 30, "count": { "operator": ">=", "value": 3 } }""", "low" },
        { "glucose_count", """{ "schema_version": 2, "reading": { "operator": ">", "value": 250 }, "window_minutes": 30, "percent": { "operator": ">=", "value": 50 } }""", "high" },
        { "glucose_change", """{ "schema_version": 2, "operator": "<=", "value": -30, "window_minutes": 15 }""", "undirected" },
        { "signal_loss", """{ "schema_version": 2, "timeout_minutes": 20 }""", "undirected" },
        // Composite of full child nodes — the stored shape.
        {
            "composite",
            """
            { "schema_version": 2, "operator": "and", "conditions": [
                { "type": "threshold", "threshold": { "operator": "<", "value": 70 } },
                { "type": "iob", "iob": { "operator": "<", "value": 1 } },
                { "type": "rate_of_change", "rate_of_change": { "operator": "<=", "value": -1 } }
            ] }
            """,
            "low"
        },
        {
            "composite",
            """
            { "schema_version": 2, "operator": "or", "conditions": [
                { "type": "threshold", "threshold": { "operator": "<", "value": 70 } },
                { "type": "threshold", "threshold": { "operator": ">", "value": 250 } }
            ] }
            """,
            "composite"
        },
        // A part that can fire without a level leaves no mute of one side in charge of the rule.
        {
            "composite",
            """
            { "schema_version": 2, "operator": "or", "conditions": [
                { "type": "threshold", "threshold": { "operator": "<", "value": 70 } },
                { "type": "signal_loss", "signal_loss": { "timeout_minutes": 20 } }
            ] }
            """,
            "undirected"
        },
        // A directional leaf under NOT taints the whole rule to undirected.
        { "not", """{ "schema_version": 2, "child": {"type": "threshold", "threshold": {"operator": ">", "value": 250}} }""", "undirected" },
        // Sustained passes its child's direction through.
        { "sustained", """{ "schema_version": 2, "minutes": 15, "child": {"type": "threshold", "threshold": {"operator": "<", "value": 70}} }""", "low" },
        // Unknown type / malformed input silent-fail to the all-only default.
        { "teleport", "{}", "undirected" },
    };

    [NativeTheory]
    [MemberData(nameof(Cases))]
    public void Csharp_ffi_classify_matches_the_crate_matrix(
        string conditionType, string conditionParamsJson, string expectedScopeClass)
    {
        using var doc = JsonDocument.Parse(conditionParamsJson);

        var request = new RustClassifyRequest
        {
            ConditionType = conditionType,
            ConditionParams = doc.RootElement.Clone(),
        };

        var scopeClass = RustAlertEngine.Classify(request);

        scopeClass.Should().Be(
            expectedScopeClass,
            "the C# FFI classify path must agree with the crate's classify for {0}",
            conditionType);
    }

    /// <summary>The class keeps a mute of lows off the rule; the rule still alerts on a low.</summary>
    [NativeTheory]
    [InlineData("<", "low")]
    [InlineData(">", "high")]
    public void Csharp_ffi_tells_what_a_rule_alerts_on_apart_from_its_class(string level, string on)
    {
        using var doc = JsonDocument.Parse($$"""
            { "schema_version": 2, "operator": "or", "conditions": [
                { "type": "threshold", "threshold": { "operator": "{{level}}", "value": 70 } },
                { "type": "glucose_change", "glucose_change": { "operator": "<=", "value": -30, "window_minutes": 15 } }
            ] }
            """);
        var request = new RustClassifyRequest { ConditionType = "composite", ConditionParams = doc.RootElement.Clone() };

        RustAlertEngine.Classify(request).Should().Be("undirected");
        RustAlertEngine.AlertsOn(request).Should().Equal(on, "fall");
    }

    [NativeTheory]
    [InlineData(">", "low")]
    [InlineData("<", "high")]
    public void Csharp_ffi_tells_that_a_rule_under_a_not_alerts_on_the_other_side(string level, string on)
    {
        using var doc = JsonDocument.Parse($$"""
            { "schema_version": 2, "child": { "type": "threshold", "threshold": { "operator": "{{level}}", "value": 70 } } }
            """);
        var request = new RustClassifyRequest { ConditionType = "not", ConditionParams = doc.RootElement.Clone() };

        RustAlertEngine.Classify(request).Should().Be("undirected");
        RustAlertEngine.AlertsOn(request).Should().Equal(on);
    }

    /// <summary>An absent <c>condition_params</c> is the payload-less default: undirected.</summary>
    [NativeFact]
    public void Csharp_ffi_classify_defaults_missing_params_to_undirected()
    {
        using var doc = JsonDocument.Parse("{}");
        var request = new RustClassifyRequest
        {
            ConditionType = "threshold",
            ConditionParams = doc.RootElement.Clone(),
        };

        RustAlertEngine.Classify(request).Should().Be("undirected");
    }
}
