using System.Text.Json;
using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class RuleDataNeedsTests
{
    [NativeFact]
    public void Empty_ruleset_returns_no_needs()
    {
        var result = RuleDataNeeds.Walk(Array.Empty<AlertRuleSnapshot>());

        result.Should().BeEquivalentTo(DataNeedsSet.None);
    }

    [NativeFact]
    public void Threshold_needs_only_the_sensor_state()
    {
        var rule = MakeRule(AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.Should().BeEquivalentTo(DataNeedsSet.None with { NeedsSensorState = true });
    }

    [NativeFact]
    public void Time_since_last_fluid_needs_only_the_fluid_records()
    {
        var rule = MakeRule(AlertConditionType.TimeSinceLastFluid, """{"schema_version":2,"operator":">","minutes":120}""");

        RuleDataNeeds.Walk([rule]).Should().BeEquivalentTo(DataNeedsSet.None with { NeedsFluid = true });
    }

    /// <summary>
    /// A target is read as the bucket reads its entry, at the tenant's local time; the newest reading
    /// as a threshold reads it, through the sensor's state.
    /// </summary>
    [NativeFact]
    public void A_limit_from_a_fact_needs_what_the_fact_reads()
    {
        RuleDataNeeds.Walk([MakeRule(AlertConditionType.Threshold,
                """{"schema_version":2,"operator":"<","value_from":{"fact":"target_low","offset":-10}}""")])
            .Should().BeEquivalentTo(DataNeedsSet.None with
            {
                NeedsSensorState = true,
                NeedsTargetRange = true,
                NeedsTenantTimeZone = true,
            });
        RuleDataNeeds.Walk([MakeRule(AlertConditionType.EventualGlucose,
                """{"schema_version":2,"operator":">","value_from":{"fact":"target_high"}}""")])
            .Should().BeEquivalentTo(DataNeedsSet.None with
            {
                NeedsApsDetermination = true,
                NeedsTargetRange = true,
                NeedsTenantTimeZone = true,
            });
        RuleDataNeeds.Walk([MakeRule(AlertConditionType.Predicted,
                """{"schema_version":2,"operator":"<","within_minutes":30,"value_from":{"fact":"latest_glucose","offset":-30}}""")])
            .Should().BeEquivalentTo(DataNeedsSet.None with { NeedsPredicted = true, NeedsSensorState = true });
        RuleDataNeeds.Walk([MakeRule(AlertConditionType.Predicted,
                """{"schema_version":2,"operator":"<","within_minutes":30,"value":70}""")])
            .Should().BeEquivalentTo(DataNeedsSet.None with { NeedsPredicted = true },
                "a literal limit reads no fact");
    }

    [NativeFact]
    public void Trend_leaf_needs_only_the_sensor_state()
    {
        var rule = MakeRule(AlertConditionType.Trend, """{"schema_version":2,"bucket":"rising_fast"}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.Should().BeEquivalentTo(DataNeedsSet.None with { NeedsSensorState = true });
    }

    [NativeFact]
    public void Signal_loss_and_the_sensor_state_leaf_need_what_they_read()
    {
        RuleDataNeeds.Walk([MakeRule(AlertConditionType.SignalLoss, """{"schema_version":2,"timeout_minutes":15}""")])
            .Should().BeEquivalentTo(DataNeedsSet.None, "signal loss reads the base context alone");
        RuleDataNeeds.Walk([MakeRule(AlertConditionType.SensorState, """{"schema_version":2,"states":["warming_up"]}""")])
            .Should().BeEquivalentTo(DataNeedsSet.None with { NeedsSensorState = true });
    }

    /// <summary>The loop's determination is fetched for the two leaves that read it, and only them.</summary>
    [NativeTheory]
    [InlineData(AlertConditionType.EventualGlucose)]
    [InlineData(AlertConditionType.CarbsRequired)]
    public void A_loop_leaf_needs_the_determination_alone(AlertConditionType type)
    {
        RuleDataNeeds.Walk([MakeRule(type, """{"schema_version":2,"operator":">","value":10}""")])
            .Should().BeEquivalentTo(DataNeedsSet.None with { NeedsApsDetermination = true });
    }

    /// <summary>
    /// The recent readings are fetched for the three windowed leaves, which also judge the newest
    /// reading through the sensor's state, and only them.
    /// </summary>
    [NativeTheory]
    [InlineData(AlertConditionType.GlucoseChange, """{"schema_version":2,"operator":"<=","value":-30,"window_minutes":15}""")]
    [InlineData(AlertConditionType.GlucoseExtreme, """{"schema_version":2,"of":"max","operator":">","value":250,"window_minutes":60}""")]
    [InlineData(AlertConditionType.GlucoseCount,
        """{"schema_version":2,"reading":{"operator":"<","value":70},"window_minutes":60,"count":{"operator":">=","value":3}}""")]
    public void A_windowed_leaf_needs_the_series_and_the_sensor_state(AlertConditionType type, string json)
    {
        RuleDataNeeds.Walk([MakeRule(type, json)])
            .Should().BeEquivalentTo(DataNeedsSet.None with { NeedsGlucoseSeries = true, NeedsSensorState = true });
    }

    [NativeFact]
    public void A_rule_with_no_windowed_leaf_needs_no_series() =>
        RuleDataNeeds.Walk([MakeRule(AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""")])
            .NeedsGlucoseSeries.Should().BeFalse();

    [NativeFact]
    public void Iob_leaf_inside_composite_sets_iob_need()
    {
        var json = """
        {
          "schema_version": 2,
          "operator": "and",
          "conditions": [
            { "type": "iob", "iob": { "operator": ">", "value": 2 } }
          ]
        }
        """;
        var rule = MakeRule(AlertConditionType.Composite, json);

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsIob.Should().BeTrue();
    }

    [NativeFact]
    public void Nested_composite_with_multiple_kinds_sets_all_relevant_flags()
    {
        var json = """
        {
          "schema_version": 2,
          "operator": "and",
          "conditions": [
            { "type": "iob", "iob": { "operator": ">", "value": 2 } },
            { "type": "cob", "cob": { "operator": ">", "value": 30 } },
            { "type": "predicted", "predicted": { "operator": "<", "value": 70, "within_minutes": 30 } },
            { "type": "trend", "trend": { "bucket": "falling_fast" } },
            { "type": "alert_state", "alert_state": { "alert_id": "00000000-0000-0000-0000-000000000001", "state": "firing" } }
          ]
        }
        """;
        var rule = MakeRule(AlertConditionType.Composite, json);

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsIob.Should().BeTrue();
        result.NeedsCob.Should().BeTrue();
        result.NeedsPredicted.Should().BeTrue();
        result.NeedsActiveAlerts.Should().BeTrue();
        result.NeedsReservoir.Should().BeFalse();
        result.NeedsSiteAge.Should().BeFalse();
        result.NeedsSensorAge.Should().BeFalse();
    }

    [NativeFact]
    public void Sustained_wrapper_recurses_into_child()
    {
        var json = """
        {
          "schema_version": 2,
          "minutes": 15,
          "child": { "type": "reservoir", "reservoir": { "operator": "<", "value": 20 } }
        }
        """;
        var rule = MakeRule(AlertConditionType.Sustained, json);

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsReservoir.Should().BeTrue();
    }

    [NativeFact]
    public void Not_wrapper_recurses_into_child()
    {
        var json = """
        {
          "schema_version": 2,
          "child": { "type": "site_age", "site_age": { "operator": ">", "minutes": 4320 } }
        }
        """;
        var rule = MakeRule(AlertConditionType.Not, json);

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsSiteAge.Should().BeTrue();
    }

    [NativeFact]
    public void Malformed_json_treated_as_no_needs()
    {
        var rule = MakeRule(AlertConditionType.Composite, "{ not valid json");

        var act = () => RuleDataNeeds.Walk(new[] { rule });

        act.Should().NotThrow();
        act().Should().BeEquivalentTo(DataNeedsSet.None);
    }

    [NativeFact]
    public void Multiple_rules_are_unioned()
    {
        var cobRule = MakeRule(AlertConditionType.Cob, """{"schema_version":2,"operator":">","value":10}""");
        var iobRule = MakeRule(AlertConditionType.Iob, """{"schema_version":2,"operator":">","value":1}""");

        var result = RuleDataNeeds.Walk(new[] { cobRule, iobRule });

        result.NeedsCob.Should().BeTrue();
        result.NeedsIob.Should().BeTrue();
    }

    // ----- Looping kinds -----

    [NativeFact]
    public void LoopStale_rule_sets_LastApsCycle_only()
    {
        var rule = MakeRule(AlertConditionType.LoopStale, """{"schema_version":2,"operator":">","minutes":15}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsLastApsCycle.Should().BeTrue();
        result.NeedsLastApsEnacted.Should().BeFalse();
        result.NeedsPumpStatus.Should().BeFalse();
        result.NeedsTempBasal.Should().BeFalse();
        result.NeedsUploaderStatus.Should().BeFalse();
        result.NeedsOverride.Should().BeFalse();
        result.NeedsSensitivityRatio.Should().BeFalse();
    }

    [NativeFact]
    public void LoopEnactionStale_rule_sets_LastApsEnacted_only()
    {
        // The engine reads only the enacted timestamp for it (engine-semantics.md §10, anomaly 7).
        var rule = MakeRule(AlertConditionType.LoopEnactionStale, """{"schema_version":2,"operator":">","minutes":15}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsLastApsEnacted.Should().BeTrue();
        result.NeedsLastApsCycle.Should().BeFalse();
    }

    [NativeFact]
    public void PumpSuspended_rule_sets_PumpStatus_only()
    {
        var rule = MakeRule(AlertConditionType.PumpSuspended, """{"schema_version":2,"is_active":true}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsPumpStatus.Should().BeTrue();
        result.NeedsLastApsCycle.Should().BeFalse();
    }

    [NativeFact]
    public void PumpBattery_rule_sets_PumpStatus_only()
    {
        var rule = MakeRule(AlertConditionType.PumpBattery, """{"schema_version":2,"operator":"<","value":20}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsPumpStatus.Should().BeTrue();
    }

    [NativeFact]
    public void TempBasal_rule_sets_TempBasal_only()
    {
        var rule = MakeRule(AlertConditionType.TempBasal,
            """{"schema_version":2,"metric":"rate","operator":">","value":1.5}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsTempBasal.Should().BeTrue();
        result.NeedsPumpStatus.Should().BeFalse();
    }

    [NativeFact]
    public void UploaderBattery_rule_sets_UploaderStatus_only()
    {
        var rule = MakeRule(AlertConditionType.UploaderBattery, """{"schema_version":2,"operator":"<","value":20}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsUploaderStatus.Should().BeTrue();
    }

    [NativeFact]
    public void TransmitterBattery_rule_sets_TransmitterStatus_only()
    {
        var rule = MakeRule(AlertConditionType.TransmitterBattery,
            """{"schema_version":2,"metric":"voltage_a","operator":"<","value":290}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsTransmitterStatus.Should().BeTrue();
        result.NeedsUploaderStatus.Should().BeFalse();
    }

    [NativeFact]
    public void OverrideActive_rule_sets_Override_only()
    {
        var rule = MakeRule(AlertConditionType.OverrideActive, """{"schema_version":2,"is_active":true}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsOverride.Should().BeTrue();
    }

    [NativeFact]
    public void SensitivityRatio_rule_sets_SensitivityRatio_only()
    {
        var rule = MakeRule(AlertConditionType.SensitivityRatio, """{"schema_version":2,"operator":"<","value":0.8}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsSensitivityRatio.Should().BeTrue();
    }

    [NativeFact]
    public void TimeOfDay_rule_sets_TenantTimeZone_so_evaluator_can_fall_back_to_tenant_tz()
    {
        // TimeOfDayEvaluator falls back to SensorContext.TenantTimeZoneId when the rule's
        // own Timezone is null (which is the default the UI saves). Without requesting the
        // tenant timezone here, the enricher would skip the TherapySettings fetch and the
        // evaluator would silently fall back to UTC — firing at the wrong wall-clock hour
        // for non-UTC tenants.
        var rule = MakeRule(AlertConditionType.TimeOfDay,
            """{"schema_version":2,"from":"10:00","to":"14:00","timezone":null}""");

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsTenantTimeZone.Should().BeTrue();
    }

    [NativeFact]
    public void Composite_with_loop_stale_inside_not_sustained_sets_LastApsCycle()
    {
        var json = """
        {
          "schema_version": 2,
          "operator": "and",
          "conditions": [
            {
              "type": "not",
              "not": {
                "child": {
                  "type": "sustained",
                  "sustained": {
                    "minutes": 5,
                    "child": { "type": "loop_stale", "loop_stale": { "operator": ">", "minutes": 15 } }
                  }
                }
              }
            }
          ]
        }
        """;
        var rule = MakeRule(AlertConditionType.Composite, json);

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsLastApsCycle.Should().BeTrue();
    }

    [NativeTheory]
    [InlineData("""{"schema_version":2,"operator":"and"}""")]
    [InlineData("""{"schema_version":2,"operator":"and","conditions":[null]}""")]
    [InlineData("""{"schema_version":2,"operator":"and","conditions":[{"iob":{"operator":">","value":2}}]}""")]
    [InlineData("""{"schema_version":2,"operator":"and","conditions":[{"type":"not","not":{}}]}""")]
    [InlineData("""{"schema_version":2,"operator":"and","conditions":[{"type":"composite","composite":{"operator":"or"}}]}""")]
    public void Malformed_stored_composite_does_not_abort_the_batch(string json)
    {
        var bad = MakeRule(AlertConditionType.Composite, json);
        var iob = MakeRule(AlertConditionType.Iob, """{"schema_version":2,"operator":">","value":2}""");

        var result = RuleDataNeeds.Walk(new[] { bad, iob });

        result.NeedsIob.Should().BeTrue();
    }

    [NativeFact]
    public void Not_and_sustained_with_null_child_contribute_no_needs()
    {
        var not = MakeRule(AlertConditionType.Not, """{"schema_version":2}""");
        var sustained = MakeRule(AlertConditionType.Sustained, """{"schema_version":2,"minutes":5}""");

        var result = RuleDataNeeds.Walk(new[] { not, sustained });

        result.Should().BeEquivalentTo(DataNeedsSet.None);
    }

    private const string CobZero = """{"schema_version":2,"type":"cob","cob":{"operator":"==","value":0}}""";

    [NativeFact]
    public void Enabled_auto_resolve_condition_sets_a_need_the_body_does_not()
    {
        var rule = MakeRule(AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""", true, CobZero);

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsCob.Should().BeTrue();
    }

    [NativeFact]
    public void Disabled_auto_resolve_condition_contributes_no_needs()
    {
        var rule = MakeRule(AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""", false, CobZero);

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.Should().BeEquivalentTo(DataNeedsSet.None with { NeedsSensorState = true });
    }

    [NativeFact]
    public void Nested_auto_resolve_tree_is_walked_with_the_per_node_selections()
    {
        var trackerId = Guid.NewGuid();
        var autoResolve = $$"""
        {
          "schema_version": 2,
          "type": "composite",
          "composite": {
            "operator": "and",
            "conditions": [
              {
                "type": "not",
                "not": { "child": { "type": "iob", "iob": { "operator": ">", "value": 2 } } }
              },
              { "type": "tracker_age", "tracker_age": { "tracker_definition_id": "{{trackerId}}", "operator": ">", "minutes": 60 } }
            ]
          }
        }
        """;
        var rule = MakeRule(AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""", true, autoResolve);

        var result = RuleDataNeeds.Walk(new[] { rule });

        result.NeedsIob.Should().BeTrue();
        result.ReferencedTrackerDefinitions.Should().BeEquivalentTo(new[] { trackerId });
    }

    [NativeTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{not json")]
    [InlineData("""{"schema_version":2,"type":"composite","composite":{"operator":"and"}}""")]
    public void Malformed_auto_resolve_does_not_abort_the_batch(string? autoResolve)
    {
        var bad = MakeRule(AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""", true, autoResolve);
        var iob = MakeRule(AlertConditionType.Iob, """{"schema_version":2,"operator":">","value":2}""");

        var result = RuleDataNeeds.Walk(new[] { bad, iob });

        result.NeedsIob.Should().BeTrue();
        result.NeedsCob.Should().BeFalse();
    }

    [NativeTheory]
    [InlineData("""{"schema_version":2,"mode":"Suspended","is_active":true}""")]
    [InlineData("""{"schema_version":2,"mode":"Automatic","is_active":false,"for_minutes":5}""")]
    public void A_pump_state_leaf_needs_the_pump_modes(string conditionParams)
    {
        var rule = MakeRule(AlertConditionType.PumpState, conditionParams);

        RuleDataNeeds.Walk(new[] { rule }).NeedsPumpModes.Should().BeTrue();
    }

    [NativeFact]
    public void A_rule_without_a_pump_state_leaf_does_not_need_the_pump_modes()
    {
        var rule = MakeRule(AlertConditionType.Iob, """{"schema_version":2,"operator":">","value":2}""");

        RuleDataNeeds.Walk(new[] { rule }).NeedsPumpModes.Should().BeFalse();
    }

    /// <summary>The kinds whose fact needs no optional fetch.</summary>
    private static readonly Dictionary<AlertConditionType, string> NeedsNothing = new()
    {
        [AlertConditionType.SignalLoss] = "reads the base context",
        [AlertConditionType.Staleness] = "reads the base context",
        [AlertConditionType.Composite] = "a node, its leaves declare their own",
        [AlertConditionType.Not] = "a node, its child declares its own",
        [AlertConditionType.Sustained] = "a node, its child declares its own",
        [AlertConditionType.DoNotDisturb] = "fetched on every pass",
    };

    [Theory]
    [MemberData(nameof(EveryKind))]
    public void Every_kind_declares_a_need_or_is_exempt(AlertConditionType kind)
    {
        // The two selections are read from operands.
        var operands = JsonSerializer.SerializeToElement(new
        {
            category = nameof(StateSpanCategory.Exercise),
            tracker_definition_id = Guid.NewGuid(),
        });

        var needs = RuleDataNeeds.Of(new ConditionLeaf(kind, operands));

        var declares = needs.ReferencedStateSpans.Count > 0
            || needs.ReferencedTrackerDefinitions.Count > 0
            || needs with
            {
                ReferencedStateSpans = DataNeedsSet.None.ReferencedStateSpans,
                ReferencedTrackerDefinitions = DataNeedsSet.None.ReferencedTrackerDefinitions,
            } != DataNeedsSet.None;
        declares.Should().Be(!NeedsNothing.ContainsKey(kind),
            "{0} needs a case in RuleDataNeeds or an entry with its reason in NeedsNothing, not both", kind);
    }

    public static TheoryData<AlertConditionType> EveryKind => new(Enum.GetValues<AlertConditionType>());

    private static AlertRuleSnapshot MakeRule(
        AlertConditionType type, string json, bool autoResolveEnabled = false, string? autoResolveParams = null) =>
        new(Id: Guid.NewGuid(),
            TenantId: Guid.NewGuid(),
            Name: "test-rule",
            ConditionType: type,
            ConditionParams: json,
            Severity: AlertRuleSeverity.Warning,
            ClientConfiguration: "{}",
            SortOrder: 0,
            AutoResolveEnabled: autoResolveEnabled,
            AutoResolveParams: autoResolveParams);
}
