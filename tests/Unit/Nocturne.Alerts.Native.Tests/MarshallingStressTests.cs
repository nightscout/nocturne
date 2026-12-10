using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.Core.Alerts.Native;
using Xunit;

namespace Nocturne.Alerts.Native.Tests;

/// <summary>
/// FFI marshalling stress: very large condition trees, non-ASCII payloads
/// (emoji, CJK), null/empty fields, and the error-envelope-to-typed-exception
/// path.
/// </summary>
public class MarshallingStressTests
{
    private static readonly Guid RuleId = Guid.Parse("00000000-0000-0000-0000-0000000000aa");

    private static JsonElement Element(JsonNode node) =>
        JsonSerializer.SerializeToElement(node, AlertEnvelopeJson.Options);

    private static JsonElement EmptyContext() => Element(new JsonObject());

    [NativeFact]
    public void Version_is_a_semver_string()
    {
        RustAlertEngine.Version().Should().MatchRegex(new Regex(@"^\d+\.\d+\.\d+$"));
    }

    [NativeFact]
    public void Huge_condition_tree_round_trips()
    {
        const int leafCount = 400;
        var conditions = new JsonArray();
        for (var i = 0; i < leafCount; i++)
        {
            conditions.Add(new JsonObject
            {
                ["type"] = "threshold",
                ["threshold"] = new JsonObject { ["operator"] = "<", ["value"] = i },
            });
        }
        var conditionParams = new JsonObject { ["schema_version"] = 2, ["operator"] = "or", ["conditions"] = conditions };

        var rule = new RustAlertRule
        {
            Id = RuleId,
            ConditionType = "composite",
            ConditionParams = Element(conditionParams),
        };
        var context = Element(new JsonObject
        {
            ["latest_value"] = 100,
            ["latest_timestamp"] = "2026-01-05T12:00:00Z",
        });

        var response = RustAlertEngine.Evaluate(
            rule, context, new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc), includeLeaves: true);

        var result = JsonNode.Parse(response.Result!.Value.GetRawText())!;
        // the threshold is strict (latest < value): leaves 0..100 are false, 101..399 true.
        result["root"]!.GetValue<bool>().Should().BeTrue();
        var leaves = result["leaves"]!.AsArray();
        leaves.Should().HaveCount(leafCount);
        leaves[50]!["value"]!.GetValue<bool>().Should().BeFalse();
        leaves[250]!["value"]!.GetValue<bool>().Should().BeTrue();

        // leaf_paths over the same tree: a full ConditionNode wrapping the payload.
        var payload = conditionParams.DeepClone().AsObject();
        payload.Remove("schema_version");
        var node = new JsonObject { ["schema_version"] = 2, ["type"] = "composite", ["composite"] = payload };
        var paths = RustAlertEngine.LeafPaths(Element(node));
        paths.Root.Should().Be("composite");
        paths.Leaves.Should().HaveCount(leafCount);
        paths.Paths.Should().HaveCount(leafCount + 1); // every leaf slot + the composite root
        paths.Leaves![0].Path.Should().Be("composite[0].threshold");
        paths.Leaves[leafCount - 1].Path.Should().Be($"composite[{leafCount - 1}].threshold");
    }

    [NativeFact]
    public void Non_ascii_strings_round_trip_through_the_boundary()
    {
        // The state-span state string must match exactly between rule payload
        // and context, so emoji/CJK surviving UTF-8 marshalling is observable
        // through the evaluation result, not just echoed bytes.
        const string spanState = "运动🏃‍♀️ — ナイトスカウト ✨";
        var rule = new RustAlertRule
        {
            Id = RuleId,
            ConditionType = "state_span_active",
            ConditionParams = Element(new JsonObject
            {
                ["schema_version"] = 2,
                ["category"] = "Exercise",
                ["state"] = spanState,
                ["is_active"] = true,
            }),
        };
        var context = Element(new JsonObject
        {
            ["active_state_spans"] = new JsonArray
            {
                new JsonObject
                {
                    ["category"] = "Exercise",
                    ["state"] = spanState,
                    ["started_at"] = "2026-01-05T11:00:00Z",
                },
            },
        });

        var response = RustAlertEngine.Evaluate(
            rule, context, new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc), includeLeaves: true);

        var result = JsonNode.Parse(response.Result!.Value.GetRawText())!;
        result["root"]!.GetValue<bool>().Should().BeTrue("the non-ASCII state string must survive the round trip intact");

        // And a near-miss state string must NOT match (catches mangled encodings
        // that would also mangle the probe string).
        var mismatchContext = Element(new JsonObject
        {
            ["active_state_spans"] = new JsonArray
            {
                new JsonObject
                {
                    ["category"] = "Exercise",
                    ["state"] = spanState + "!",
                    ["started_at"] = "2026-01-05T11:00:00Z",
                },
            },
        });
        var mismatch = RustAlertEngine.Evaluate(rule, mismatchContext, new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc));
        JsonNode.Parse(mismatch.Result!.Value.GetRawText())!["root"]!.GetValue<bool>().Should().BeFalse();
    }

    [NativeTheory]
    [InlineData("null", "payload_missing at 'threshold'")]
    [InlineData("""{"schema_version":2}""", "field_missing at 'threshold' (field 'operator'); field_missing at 'threshold' (field 'value')")]
    public void Condition_params_that_cannot_be_evaluated_throw_typed_exception(string conditionParams, string issues)
    {
        var rule = new RustAlertRule
        {
            Id = RuleId,
            ConditionType = "threshold",
            ConditionParams = JsonDocument.Parse(conditionParams).RootElement.Clone(),
        };

        var act = () => RustAlertEngine.Evaluate(rule, EmptyContext(), new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc));

        act.Should().Throw<RustAlertEngineException>()
            .WithMessage($"*malformed condition_params for 'threshold': {issues}*")
            .Which.IsConditionRejection.Should().BeTrue();
    }

    [NativeFact]
    public void Unknown_condition_type_throws_typed_exception()
    {
        var rule = new RustAlertRule
        {
            Id = RuleId,
            ConditionType = "definitely_not_a_condition",
            ConditionParams = Element(new JsonObject()),
        };

        var act = () => RustAlertEngine.Evaluate(rule, EmptyContext(), new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc));

        act.Should().Throw<RustAlertEngineException>()
            .WithMessage("*unknown condition_type 'definitely_not_a_condition'*")
            .Which.IsConditionRejection.Should().BeTrue();
    }

    [NativeFact]
    public void An_invalid_renotify_is_a_renotify_rejection_on_evaluation_and_on_an_action_and_a_malformed_condition_is_not()
    {
        var now = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
        var rule = new RustAlertRule
        {
            Id = RuleId,
            ConditionType = "threshold",
            ConditionParams = JsonDocument.Parse("""{"schema_version":2,"operator":"<","value":70}""").RootElement.Clone(),
            Renotify = new RustRenotify { IntervalMinutes = 0, Steps = [] },
        };

        var refused = () => RustAlertEngine.Evaluate(rule, EmptyContext(), now);
        var malformed = () => RustAlertEngine.Evaluate(
            rule with { ConditionParams = JsonDocument.Parse("null").RootElement.Clone(), Renotify = null },
            EmptyContext(), now);

        var refusedAction = () => RustAlertEngine.TrackerAct(new RustTrackerActRequest
        {
            Tracker = new RustTrackerState { State = "active", ActiveExcursionOrdinal = 1, UpdatedAt = now, LastExcursionOrdinal = 1 },
            Now = now,
            Action = new RustLifecycleAction { Type = RustLifecycleActionType.Repeat },
            Renotify = rule.Renotify,
        });

        refused.Should().Throw<RustAlertEngineException>().Which.IsRenotifyRejection.Should().BeTrue();
        refusedAction.Should().Throw<RustAlertEngineException>().Which.IsRenotifyRejection.Should().BeTrue();
        malformed.Should().Throw<RustAlertEngineException>().Which.IsRenotifyRejection.Should().BeFalse();
    }

    [NativeFact]
    public void Unsupported_schema_version_throws_typed_exception()
    {
        var request = new RustEvaluateRequest
        {
            SchemaVersion = 42,
            Rule = new RustAlertRule
            {
                Id = RuleId,
                ConditionType = "threshold",
                ConditionParams = Element(new JsonObject()),
            },
            Context = EmptyContext(),
            Now = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc),
        };

        var act = () => RustAlertEngine.Evaluate(request);

        act.Should().Throw<RustAlertEngineException>().WithMessage("*unsupported schema_version 42*")
            .Which.IsConditionRejection.Should().BeFalse();
    }

    [NativeFact]
    public void Malformed_envelope_returns_error_envelope_at_the_raw_layer()
    {
        var raw = AlertsInterop.Evaluate("{ this is not json");

        var envelope = JsonNode.Parse(raw)!;
        envelope["ok"]!.GetValue<bool>().Should().BeFalse();
        envelope["error"]!.GetValue<string>().Should().Contain("invalid request envelope");
        envelope["schema_version"]!.GetValue<int>().Should().Be(1);
    }

    [NativeFact]
    public void Malformed_leaf_paths_node_throws_typed_exception()
    {
        // `type` must be a string.
        var node = JsonSerializer.SerializeToElement(new { type = 5 });

        var act = () => RustAlertEngine.LeafPaths(node);

        act.Should().Throw<RustAlertEngineException>().WithMessage("*malformed condition node*");
    }

    [NativeFact]
    public void Leaf_paths_honours_root_override()
    {
        var node = Element(new JsonObject
        {
            ["schema_version"] = 2,
            ["type"] = "sustained",
            ["sustained"] = new JsonObject
            {
                ["minutes"] = 5,
                ["child"] = new JsonObject
                {
                    ["type"] = "threshold",
                    ["threshold"] = new JsonObject { ["operator"] = ">", ["value"] = 180 },
                },
            },
        });

        var response = RustAlertEngine.LeafPaths(node, root: "auto_resolve");

        response.Root.Should().Be("auto_resolve");
        response.Paths.Should().Equal("auto_resolve", "auto_resolve[0].threshold");
        response.Leaves.Should().ContainSingle()
            .Which.Should().Be(new RustLeafPath(0, "auto_resolve[0].threshold"));
    }

    [NativeFact]
    public void Sustained_state_threads_through_typed_wrapper()
    {
        var rule = new RustAlertRule
        {
            Id = RuleId,
            ConditionType = "sustained",
            ConditionParams = Element(new JsonObject
            {
                ["schema_version"] = 2,
                ["minutes"] = 10,
                ["child"] = new JsonObject
                {
                    ["type"] = "threshold",
                    ["threshold"] = new JsonObject { ["operator"] = "<", ["value"] = 70 },
                },
            }),
        };
        var context = Element(new JsonObject
        {
            ["latest_value"] = 60,
            ["latest_timestamp"] = "2026-01-05T12:00:00Z",
        });

        var first = RustAlertEngine.Evaluate(rule, context, new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc));
        first.Timers.Should().ContainKey("sustained")
            .WhoseValue.Should().Be(new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc));
        first.Tracker!.State.Should().Be("idle");
        first.Tracker.LastExcursionOrdinal.Should().BeNull();

        var second = RustAlertEngine.Evaluate(
            rule, context, new DateTime(2026, 1, 5, 12, 10, 0, DateTimeKind.Utc), first.Timers, first.Tracker);

        JsonNode.Parse(second.Result!.Value.GetRawText())!["root"]!.GetValue<bool>().Should().BeTrue();
        second.Tracker!.State.Should().Be("active");
        second.Tracker.ActiveExcursionOrdinal.Should().Be(1);
        second.Tracker.LastExcursionOrdinal.Should().Be(1);
        second.Tracker.UpdatedAt.Should().Be(new DateTime(2026, 1, 5, 12, 10, 0, DateTimeKind.Utc));
    }
}
