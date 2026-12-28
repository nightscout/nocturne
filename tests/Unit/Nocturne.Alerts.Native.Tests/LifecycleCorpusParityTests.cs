using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.Core.Alerts.Native;
using Xunit;

namespace Nocturne.Alerts.Native.Tests;

/// <summary>
/// Every lifecycle corpus scenario driven through the typed tracker bindings, threading the
/// returned <see cref="RustTrackerState"/> between steps as a host does, must match its committed
/// snapshot. A stored <c>client_configuration</c> is text, so a step's object is sent as its text.
/// </summary>
public class LifecycleCorpusParityTests
{
    public static TheoryData<string> ScenarioNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in CorpusLocator.EnumerateLifecycleScenarioNames())
            data.Add(name);
        return data;
    }

    [Fact]
    public void Corpus_contains_at_least_20_lifecycle_scenarios()
    {
        CorpusLocator.EnumerateLifecycleScenarioNames().Should().HaveCountGreaterThanOrEqualTo(
            20, "a path bug must not silently shrink the suite");
    }

    [NativeTheory]
    [MemberData(nameof(ScenarioNames))]
    public async Task The_typed_bindings_reproduce_the_committed_snapshot(string scenarioName)
    {
        var (scenario, expected) = await CorpusLocator.LoadLifecycleScenarioAsync(scenarioName);

        RustTrackerState? tracker = null;
        Dictionary<string, DateTime>? timers = null, notTrue = null;
        var steps = new JsonArray();
        foreach (var step in scenario["steps"]!.AsArray())
        {
            if (step!["call"]!.GetValue<string>() == "evaluate")
            {
                var evaluated = RustAlertEngine.Evaluate(new RustEvaluateRequest
                {
                    Rule = step["rule"].Deserialize<RustAlertRule>(AlertEnvelopeJson.Options)!,
                    Context = step["context"].Deserialize<JsonElement>(),
                    Now = step["now"].Deserialize<DateTime>(AlertEnvelopeJson.Options),
                    Tracker = tracker,
                    Timers = timers,
                    NotTrue = notTrue,
                    Supersession = step["supersession"].Deserialize<RustSupersession>(AlertEnvelopeJson.Options),
                    Arrivals = step["arrivals"].Deserialize<List<RustArrival>>(AlertEnvelopeJson.Options),
                });
                var typed = RustAlertEngine.GetRuleResult(evaluated);
                typed.AcknowledgementEnded.Should().Be(evaluated.Result!.Value.TryGetProperty("acknowledgement_ended", out _));
                (typed.Renotify?.AfterGap ?? false).Should().Be(
                    evaluated.Result.Value.TryGetProperty("renotify", out var sent) && sent.TryGetProperty("after_gap", out _));
                (tracker, timers, notTrue) = (evaluated.Tracker, evaluated.Timers, evaluated.NotTrue);
                steps.Add(new JsonObject
                {
                    ["result"] = JsonNode.Parse(evaluated.Result!.Value.GetRawText()),
                    ["tracker"] = Project(tracker!),
                });
                continue;
            }

            var (transition, malformed, next) = Run(step!, tracker);
            tracker = next;
            var projected = new JsonObject();
            if (malformed)
                projected["malformed_policy"] = true;
            projected["transition"] = transition;
            projected["tracker"] = Project(next);
            steps.Add(projected);
        }

        var actual = new JsonObject
        {
            ["schema_version"] = 1,
            ["scenario"] = scenarioName,
            ["steps"] = steps,
        };
        var failures = new List<string>();
        JsonNodeDiff.Compare(actual, expected, $"lifecycle scenario {scenarioName}", "ffi", failures);
        failures.Should().BeEmpty("the bindings must reproduce the committed snapshot; differences:\n{0}",
            string.Join("\n", failures));
    }

    private static (JsonNode Transition, bool Malformed, RustTrackerState Tracker) Run(JsonNode step, RustTrackerState? tracker)
    {
        var now = step["now"]!.GetValue<DateTime>().ToUniversalTime();
        switch (step["call"]!.GetValue<string>())
        {
            case "tracker_process":
                return Tracked(RustAlertEngine.TrackerProcess(new RustTrackerProcessRequest
                {
                    Tracker = tracker,
                    Now = now,
                    ConditionMet = step["condition_met"]?.GetValue<bool>() ?? false,
                    AutoResolveMet = step["auto_resolve_met"]?.GetValue<bool>() ?? false,
                    RuleId = RuleId(step),
                    Supersession = step["supersession"].Deserialize<RustSupersession>(AlertEnvelopeJson.Options),
                    Renotify = Renotify(step),
                }));
            case "tracker_force_close":
                return Tracked(RustAlertEngine.TrackerForceClose(new RustTrackerForceCloseRequest
                {
                    Tracker = tracker,
                    Now = now,
                    Reason = step["reason"].Deserialize<RustCloseReason>(AlertEnvelopeJson.Options),
                }));
            case "tracker_close_elapsed_hysteresis":
                return Tracked(RustAlertEngine.TrackerCloseElapsedHysteresis(new RustTrackerCloseElapsedHysteresisRequest
                {
                    Tracker = tracker,
                    Now = now,
                }));
            case "tracker_act":
                var action = step["action"]!.DeepClone().AsObject();
                if (action["client_configuration"] is JsonObject configuration)
                    action["client_configuration"] = configuration.ToJsonString();
                var response = RustAlertEngine.TrackerAct(new RustTrackerActRequest
                {
                    Tracker = tracker,
                    Now = now,
                    Action = action.Deserialize<RustLifecycleAction>(AlertEnvelopeJson.Options)!,
                    RuleId = RuleId(step),
                    Renotify = Renotify(step),
                });
                return (Node(response.Transition), response.MalformedPolicy, response.Tracker!);
            case var other:
                throw new InvalidOperationException($"unknown call '{other}'");
        }
    }

    private static Guid? RuleId(JsonNode step) => step["rule_id"]?.GetValue<Guid>();

    private static RustRenotify? Renotify(JsonNode step) =>
        step["renotify"].Deserialize<RustRenotify>(AlertEnvelopeJson.Options);

    private static (JsonNode, bool, RustTrackerState) Tracked(RustTrackerResponse response) =>
        (Node(response.Transition), false, response.Tracker!);

    private static JsonNode Node<T>(T value) => JsonSerializer.SerializeToNode(value, AlertEnvelopeJson.Options)!;

    private static JsonObject Project(RustTrackerState tracker)
    {
        var t = new JsonObject();
        if (tracker.State is { } state)
            t["state"] = state;
        if (tracker.AcknowledgedAt is { } acknowledged)
            t["acknowledged_at"] = Node(acknowledged);
        if (tracker.SnoozedUntil is { } until)
            t["snoozed_until"] = Node(until);
        if (tracker.SnoozeCount > 0)
            t["snooze_count"] = tracker.SnoozeCount;
        if (tracker.SilencedSince is { } silenced)
            t["silenced_since"] = Node(silenced);
        if (tracker.RenotifyCount > 0)
            t["renotify_count"] = tracker.RenotifyCount;
        if (tracker.RenotifyFrom is { } from)
            t["renotify_from"] = Node(from);
        if (tracker.WatchedUntil is { } watched)
            t["watched_until"] = Node(watched);
        return t;
    }
}
