using System.Text.Json;
using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Engines;

public class RustEnvelopeMapperTests
{
    private static SensorContext BuildContext() => new()
    {
        LatestValue = 100,
        LatestTimestamp = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc),
        TrendRate = -1.5m,
        LastReadingAt = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc),
    };

    private static AlertRule Rule(bool autoResolveEnabled, string? autoResolveParams) => new()
    {
        Id = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
        AutoResolveEnabled = autoResolveEnabled,
        AutoResolveParams = autoResolveParams,
    };

    private const string AutoResolveNode = """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":90}}""";

    [Fact]
    public void BuildRule_sends_auto_resolve_params_when_enabled()
    {
        var wire = RustEnvelopeMapper.BuildRule(Rule(autoResolveEnabled: true, AutoResolveNode));

        wire.AutoResolveParams!.Value.GetProperty("type").GetString().Should().Be("threshold");
    }

    [Fact]
    public void BuildRule_omits_auto_resolve_params_when_disabled()
    {
        RustEnvelopeMapper.BuildRule(Rule(autoResolveEnabled: false, AutoResolveNode))
            .AutoResolveParams.Should().BeNull();
    }

    [NativeFact]
    public void BuildRule_switches_auto_resolve_off_only_for_a_tree_that_reads_a_deleted_rule()
    {
        var deleted = Guid.NewGuid();
        bool Resolves(string tree) => RustEnvelopeMapper
            .BuildRule(Rule(autoResolveEnabled: true, tree), deletedRules: new HashSet<Guid> { deleted }).AutoResolveEnabled;

        Resolves(AlertStateTrees.NotFiring(deleted)).Should().BeFalse();
        Resolves(AlertStateTrees.NotFiring(Guid.NewGuid())).Should().BeTrue();
        Resolves(AutoResolveNode).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildRule_sends_null_for_unparseable_auto_resolve_params(bool enabled)
    {
        RustEnvelopeMapper.BuildRule(Rule(enabled, "{ not json"))
            .AutoResolveParams.Should().BeNull();
    }

    [Theory]
    [InlineData(AlertRuleOnUnknown.Hold)]
    [InlineData(AlertRuleOnUnknown.Met)]
    [InlineData(AlertRuleOnUnknown.NotMet)]
    public void BuildRule_sends_the_rules_on_unknown(string onUnknown)
    {
        var rule = Rule(autoResolveEnabled: false, null);
        rule.OnUnknown = onUnknown;

        var wire = JsonSerializer.SerializeToElement(RustEnvelopeMapper.BuildRule(rule));

        wire.GetProperty("on_unknown").GetString().Should().Be(onUnknown);
    }

    /// <summary>
    /// The engine starts an alert's repeats when it opens one. Given the policy while the alert is open, it
    /// would restart the interval on an evaluation, and the repeat the sweep owes would come late.
    /// </summary>
    [Fact]
    public void BuildRule_sends_the_repeat_policy_only_while_no_alert_is_open()
    {
        var rule = Rule(autoResolveEnabled: false, null);
        rule.Renotify = new AlertRenotify(15);

        RustEnvelopeMapper.BuildRule(rule, opening: true).Renotify!.IntervalMinutes.Should().Be(15);
        RustEnvelopeMapper.BuildRule(rule, opening: false).Renotify.Should().BeNull();
    }

    [Theory]
    [InlineData("Automatic")]
    [InlineData("Turbo")]
    public void BuildContext_sends_every_active_pump_mode_as_written(string mode)
    {
        var started = new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc);
        var context = BuildContext() with
        {
            ActivePumpModes = [new PumpModeSnapshot("Suspended", started.AddHours(1)), new PumpModeSnapshot(mode, started)],
        };

        var wire = RustEnvelopeMapper.BuildContext(context).GetProperty("active_pump_modes");

        wire.EnumerateArray().Select(m => m.GetProperty("mode").GetString()).Should().Equal("Suspended", mode);
        wire[1].GetProperty("started_at").GetDateTime().Should().Be(started);
    }

    [Fact]
    public void BuildContext_omits_the_pump_modes_when_none_is_active()
    {
        RustEnvelopeMapper.BuildContext(BuildContext()).TryGetProperty("active_pump_modes", out _)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(30)]
    public void BuildRule_sends_the_rules_glucose_freshness_bound(int? minutes)
    {
        var rule = Rule(autoResolveEnabled: false, null);
        rule.GlucoseFreshnessMinutes = minutes;

        var wire = JsonSerializer.SerializeToElement(RustEnvelopeMapper.BuildRule(rule));

        int? sent = wire.TryGetProperty("glucose_freshness_minutes", out var value)
                    && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;
        sent.Should().Be(minutes);
    }

    [Fact]
    public void BuildRule_sends_when_the_rule_was_enabled_and_omits_none()
    {
        var rule = Rule(autoResolveEnabled: false, null);
        rule.EnabledAt = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);

        var wire = JsonSerializer.SerializeToElement(RustEnvelopeMapper.BuildRule(rule), AlertEnvelopeJson.Options);

        wire.GetProperty("enabled_at").GetDateTimeOffset()
            .Should().Be(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));

        rule.EnabledAt = null;
        var unrecorded = JsonSerializer.SerializeToElement(RustEnvelopeMapper.BuildRule(rule), AlertEnvelopeJson.Options);
        (unrecorded.TryGetProperty("enabled_at", out var value) && value.ValueKind != JsonValueKind.Null)
            .Should().BeFalse();
    }

    [Fact]
    public void BuildContext_sends_when_the_reading_was_received()
    {
        var received = new DateTime(2026, 1, 5, 12, 20, 0, DateTimeKind.Utc);
        var context = BuildContext() with { LatestReceivedAt = received };

        RustEnvelopeMapper.BuildContext(context).GetProperty("latest_received_at").GetDateTime()
            .Should().Be(received);
    }

    [Fact]
    public void BuildContext_sends_the_reservoir_bounds_and_floor_only_when_set()
    {
        var upper = RustEnvelopeMapper.BuildContext(
            BuildContext() with { ReservoirUnits = 50, ReservoirIsUpperBound = true, ReservoirFloor = 36.5m });
        upper.GetProperty("reservoir_is_upper_bound").GetBoolean().Should().BeTrue();
        upper.GetProperty("reservoir_floor").GetDecimal().Should().Be(36.5m);
        upper.TryGetProperty("reservoir_is_lower_bound", out _).Should().BeFalse();

        var lower = RustEnvelopeMapper.BuildContext(BuildContext() with { ReservoirUnits = 50, ReservoirIsLowerBound = true });
        lower.GetProperty("reservoir_is_lower_bound").GetBoolean().Should().BeTrue();
        lower.TryGetProperty("reservoir_is_upper_bound", out _).Should().BeFalse();
        lower.TryGetProperty("reservoir_floor", out _).Should().BeFalse();
    }

    [Fact]
    public void BuildContext_sends_a_lone_named_curve_and_a_lone_recent_reading()
    {
        var at = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
        var context = BuildContext() with
        {
            PredictionCurves = new Dictionary<ForecastCurve, IReadOnlyList<PredictedGlucosePoint>>
            {
                [ForecastCurve.Iob] = [new PredictedGlucosePoint(5, 64m)],
            },
            GlucoseSeries = [new GlucoseSeriesPoint(at, 55m)],
        };

        var wire = RustEnvelopeMapper.BuildContext(context);

        var curve = wire.GetProperty("prediction_curves").GetProperty("iob");
        curve.GetArrayLength().Should().Be(1);
        curve[0].GetProperty("offset_minutes").GetInt32().Should().Be(5);
        curve[0].GetProperty("mgdl").GetDecimal().Should().Be(64m);
        var series = wire.GetProperty("glucose_series");
        series.GetArrayLength().Should().Be(1);
        series[0].GetProperty("at").GetDateTime().Should().Be(at);
        series[0].GetProperty("mgdl").GetDecimal().Should().Be(55m);
    }

    [Fact]
    public void BuildContext_sends_an_unknown_temp_basal_only_when_it_is_one()
    {
        RustEnvelopeMapper.BuildContext(BuildContext() with { ActiveTempBasalUnknown = true })
            .GetProperty("active_temp_basal_unknown").GetBoolean().Should().BeTrue();
        RustEnvelopeMapper.BuildContext(BuildContext())
            .TryGetProperty("active_temp_basal_unknown", out _).Should().BeFalse();
    }

    [Fact]
    public void BuildContext_sends_the_keys_of_overrun_state_spans_only_when_there_are_some()
    {
        var keys = RustEnvelopeMapper.BuildContext(BuildContext() with
        {
            OverrunStateSpans = new HashSet<(StateSpanCategory, string?)>
            {
                (StateSpanCategory.PumpConnectivity, null),
                (StateSpanCategory.Exercise, "Running"),
            },
        }).GetProperty("overrun_state_spans").EnumerateArray()
            .Select(k => (
                k.GetProperty("category").GetString(),
                k.TryGetProperty("state", out var state) ? state.GetString() : null));

        keys.Should().BeEquivalentTo(new (string?, string?)[] { ("PumpConnectivity", null), ("Exercise", "Running") });
        RustEnvelopeMapper.BuildContext(BuildContext())
            .TryGetProperty("overrun_state_spans", out _).Should().BeFalse();
    }

    [Fact]
    public void BuildContext_sends_a_windows_tenant_zone_as_iana()
    {
        var context = BuildContext() with { TenantTimeZoneId = "AUS Eastern Standard Time" };

        RustEnvelopeMapper.BuildContext(context).GetProperty("tenant_time_zone_id").GetString()
            .Should().Be("Australia/Sydney");
    }

    [Fact]
    public void BuildContext_sends_each_active_trackers_recorded_time_and_mode()
    {
        var definitionId = Guid.NewGuid();
        var startedAt = new DateTime(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc);
        var recordedAt = new DateTime(2026, 10, 23, 9, 30, 0, DateTimeKind.Utc);
        var context = BuildContext() with
        {
            ActiveTrackers = new Dictionary<Guid, ActiveTrackerReference>
            {
                [definitionId] = new(startedAt, recordedAt, IsScheduled: true),
            },
        };

        var tracker = RustEnvelopeMapper.BuildContext(context).GetProperty("active_trackers")[0];

        tracker.GetProperty("tracker_definition_id").GetGuid().Should().Be(definitionId);
        tracker.GetProperty("reference_at").GetDateTime().Should().Be(startedAt);
        tracker.GetProperty("recorded_at").GetDateTime().Should().Be(recordedAt);
        tracker.GetProperty("scheduled").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"schema_version":2,"operator":"<","value":70}""", """{"schema_version":2,"type":"threshold","threshold":{"operator":"<","value":70}}""")]
    [InlineData("""{"operator":"<","schema_version":2.0,"value":70}""", """{"schema_version":2.0,"type":"threshold","threshold":{"operator":"<","value":70}}""")]
    [InlineData("""{"direction":"below","value":70}""", """{"type":"threshold","threshold":{"direction":"below","value":70}}""")]
    [InlineData("""[70]""", """{"type":"threshold","threshold":[70]}""")]
    [InlineData("   ", """{"schema_version":2,"type":"threshold","threshold":null}""")]
    [InlineData(null, """{"schema_version":2,"type":"threshold","threshold":null}""")]
    public void WrapPayload_builds_the_full_node(string? payload, string expected)
    {
        RustEnvelopeMapper.WrapPayload("threshold", payload).Should().Be(expected);
    }

    [Fact]
    public void WrapPayload_rejects_a_payload_that_is_not_json()
    {
        var act = () => RustEnvelopeMapper.WrapPayload("threshold", "1}, \"injected\": {");

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void BuildContext_memoises_the_element_per_context_instance()
    {
        var context = BuildContext();

        var first = RustEnvelopeMapper.BuildContextBoxed(context);
        var second = RustEnvelopeMapper.BuildContextBoxed(context);

        second.Should().BeSameAs(first,
            "the orchestrator evaluates N rules against one context instance; the wire element must be built once");
    }

    [Fact]
    public void BuildContext_rebuilds_for_a_different_context_instance()
    {
        var context = BuildContext();
        var other = context with { };

        var first = RustEnvelopeMapper.BuildContextBoxed(context);
        var second = RustEnvelopeMapper.BuildContextBoxed(other);

        second.Should().NotBeSameAs(first, "the memo is keyed by reference identity, not value equality");
        JsonSerializer.Serialize((JsonElement)second).Should().Be(
            JsonSerializer.Serialize((JsonElement)first),
            "equal contexts still produce identical wire JSON");
    }
}
