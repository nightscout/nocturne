using System.Text.Json;
using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.Core.Alerts.Native;
using Xunit;

namespace Nocturne.Alerts.Native.Tests;

/// <summary>The lifecycle action entry point: response strictness, and round trips through the library.</summary>
public class LifecycleBindingTests
{
    private static readonly DateTime Now = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);

    private static readonly RustTrackerState Active = new()
    {
        State = "active",
        ActiveExcursionOrdinal = 1,
        UpdatedAt = Now.AddMinutes(-5),
        LastExcursionOrdinal = 1,
    };

    private const string PostTracker = """{"state":"active","active_excursion_ordinal":1,"updated_at":"2026-01-05T12:00:00Z"}""";

    private static string Response(string transition, string tracker = PostTracker) =>
        $$"""{"schema_version":1,"ok":true,"transition":{{transition}},"tracker":{{tracker}}}""";

    [Theory]
    [InlineData("""{"type":"acknowledged"}""")]
    [InlineData("""{"type":"snooze_extended","lapse":"trend-recovering"}""")]
    [InlineData("""{"type":"snooze_ended","lapse":"max-count","quiet":"hysteresis"}""")]
    [InlineData("""{"type":"renotify","lapse":"smart-snooze-off"}""")]
    [InlineData("""{"type":"refused","refusal":"snooze_limit"}""")]
    public void A_complete_transition_parses(string transition)
    {
        var act = () => RustAlertEngine.ParseTrackerActResponse(Response(transition), "tracker_act");

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("""{"schema_version":1,"ok":true,"tracker":{}}""", "transition")]
    [InlineData("""{"schema_version":1,"ok":true,"transition":{"type":"none"}}""", "tracker")]
    [InlineData("""{"schema_version":1,"ok":true,"transition":{"type":"renotify"},"tracker":{}}""", "transition.lapse")]
    [InlineData("""{"schema_version":1,"ok":true,"transition":{"type":"snoozed","lapse":"max-count"},"tracker":{}}""", "transition.lapse")]
    [InlineData("""{"schema_version":1,"ok":true,"transition":{"type":"snooze_ended","lapse":"max-count"},"tracker":{}}""", "transition.quiet")]
    [InlineData("""{"schema_version":1,"ok":true,"transition":{"type":"refused"},"tracker":{}}""", "transition.refusal")]
    [InlineData("""{"schema_version":1,"ok":true,"transition":{"type":"none","refusal":"snooze_limit"},"tracker":{}}""", "transition.refusal")]
    [InlineData("""{"schema_version":1,"ok":true,"transition":{"type":"none"},"tracker":{"state":"active"}}""", "tracker.updated_at")]
    public void A_response_missing_or_misplacing_a_field_throws(string json, string field)
    {
        var act = () => RustAlertEngine.ParseTrackerActResponse(json, "tracker_act");

        act.Should().Throw<RustAlertEngineException>().WithMessage($"*tracker_act*'{field}'*");
    }

    [Theory]
    [InlineData("""{"type":"muted"}""")]
    [InlineData("""{"type":"refused","refusal":"bored"}""")]
    public void A_transition_without_a_known_type_or_refusal_throws(string transition)
    {
        var act = () => RustAlertEngine.ParseTrackerActResponse(Response(transition), "tracker_act");

        act.Should().Throw<RustAlertEngineException>();
    }

    [NativeFact]
    public void Acknowledge_then_snooze_carry_the_lifecycle_on_the_tracker()
    {
        var acked = RustAlertEngine.TrackerAct(new RustTrackerActRequest
        {
            Tracker = Active,
            Now = Now,
            Action = new RustLifecycleAction { Type = RustLifecycleActionType.Acknowledge },
        });
        var snoozed = RustAlertEngine.TrackerAct(new RustTrackerActRequest
        {
            Tracker = acked.Tracker,
            Now = Now.AddMinutes(1),
            Action = new RustLifecycleAction { Type = RustLifecycleActionType.Snooze, Minutes = 15 },
        });

        acked.Transition!.Type.Should().Be(RustLifecycleOutcome.Acknowledged);
        snoozed.Transition!.Type.Should().Be(RustLifecycleOutcome.Snoozed);
        snoozed.Tracker!.AcknowledgedAt.Should().Be(Now);
        snoozed.Tracker.SnoozedUntil.Should().Be(Now.AddMinutes(16));
        snoozed.Tracker.SnoozeCount.Should().Be(1);
        snoozed.Tracker.UpdatedAt.Should().Be(Active.UpdatedAt);
    }

    [NativeFact]
    public void A_snooze_at_the_stored_cap_is_refused_and_changes_nothing()
    {
        var atCap = Active with { SnoozedUntil = Now.AddMinutes(5), SnoozeCount = 2 };

        var response = RustAlertEngine.TrackerAct(new RustTrackerActRequest
        {
            Tracker = atCap,
            Now = Now,
            Action = new RustLifecycleAction
            {
                Type = RustLifecycleActionType.Snooze,
                Minutes = 15,
                ClientConfiguration = """{"snooze":{"maxCount":2}}""",
            },
        });

        response.Transition!.Type.Should().Be(RustLifecycleOutcome.Refused);
        response.Transition.Refusal.Should().Be(RustLifecycleRefusal.SnoozeLimit);
        response.Tracker!.SnoozedUntil.Should().Be(atCap.SnoozedUntil);
        response.Tracker.SnoozeCount.Should().Be(2);
    }

    [NativeFact]
    public void A_lapse_reads_typed_readings_through_the_trend_gate()
    {
        var snoozed = Active with { SnoozedUntil = Now, SnoozeCount = 1 };

        var response = RustAlertEngine.TrackerAct(new RustTrackerActRequest
        {
            Tracker = snoozed,
            Now = Now,
            Action = new RustLifecycleAction
            {
                Type = RustLifecycleActionType.SnoozeLapsed,
                ClientConfiguration = """{"snooze":{"smartSnooze":true}}""",
                ConditionType = "threshold",
                ConditionParams = JsonSerializer.SerializeToElement(new { schema_version = 2, @operator = "<", value = 70 }),
                Readings =
                [
                    new RustTrendReading(Now.AddMinutes(-10), 50m),
                    new RustTrendReading(Now.AddMinutes(-5), 56m),
                    new RustTrendReading(Now.AddMinutes(-1), 62.5m),
                ],
            },
        });

        response.Transition!.Type.Should().Be(RustLifecycleOutcome.SnoozeExtended);
        response.Transition.Lapse.Should().Be("trend-recovering");
        response.Tracker!.SnoozedUntil.Should().Be(Now.AddMinutes(10));
        response.Tracker.SnoozeCount.Should().Be(2);
    }

    [NativeFact]
    public void The_snooze_policy_reads_each_field_and_defaults_an_unreadable_one()
    {
        var policy = RustAlertEngine.SnoozePolicy("""{"snooze":{"smartSnooze":true,"maxCount":"5","conditions":[{"type":"threshold"}]}}""");

        policy.Should().Be(new RustSnoozePolicy
        {
            SmartSnooze = true,
            ExtendMinutes = 10,
            MaxCount = 3,
            Conditions = RustSnoozeConditions.Configured,
            Malformed = true,
        });
        RustAlertEngine.SnoozePolicy(null).Should().Be(new RustSnoozePolicy
        {
            SmartSnooze = false,
            ExtendMinutes = 10,
            MaxCount = 3,
            Conditions = RustSnoozeConditions.None,
            Malformed = false,
        });
    }

    [NativeFact]
    public void The_trend_history_reaches_past_the_freshness_bound_by_the_long_slot()
    {
        RustAlertEngine.SnoozeTrendHistory().Should().Be(TimeSpan.FromMinutes(23.5));
    }

    [NativeFact]
    public void The_renotify_limits_are_the_ones_the_engine_validates_a_repeat_by()
    {
        RustAlertEngine.RenotifyLimits().Should().Be(new RenotifyLimits(1, 1440, 9, 1, 1, 9));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"min_interval_minutes":1,"max_interval_minutes":1440,"max_step_count":9,"min_step_after":1,"min_level":1,"max_level":9}""")]
    [InlineData("""{"min_interval_minutes":1,"max_interval_minutes":1440,"max_steps":9,"min_step_after":1,"min_level":1}""")]
    public void A_renotify_limits_object_that_has_drifted_from_the_binding_is_refused(string json)
    {
        var parse = () => AlertsInterop.ParseRenotifyLimits(json);

        parse.Should().Throw<JsonException>();
    }
}
