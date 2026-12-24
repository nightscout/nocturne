using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class RuleReferenceResolverTests
{
    [NativeFact]
    public void Empty_input_returns_empty()
    {
        RuleReferenceResolver.FilterEvaluable(Array.Empty<AlertRuleSnapshot>())
            .Should().BeEmpty();
    }

    [NativeFact]
    public void Rule_with_no_alert_state_references_kept()
    {
        var rule = MakeRule(Guid.NewGuid(), AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""");

        RuleReferenceResolver.FilterEvaluable(new[] { rule })
            .Should().ContainSingle().Which.Should().Be(rule);
    }

    [NativeFact]
    public void Top_level_alert_state_referencing_enabled_rule_kept()
    {
        var parentId = Guid.NewGuid();
        var parent = MakeRule(parentId, AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""");
        var child = MakeRule(Guid.NewGuid(), AlertConditionType.AlertState,
            $$"""{"schema_version":2,"alert_id":"{{parentId}}","state":"firing"}""");

        var result = RuleReferenceResolver.FilterEvaluable(new[] { parent, child });

        result.Should().HaveCount(2);
    }

    [NativeFact]
    public void Top_level_alert_state_referencing_unknown_rule_dropped()
    {
        var parent = MakeRule(Guid.NewGuid(), AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""");
        var child = MakeRule(Guid.NewGuid(), AlertConditionType.AlertState,
            $$"""{"schema_version":2,"alert_id":"{{Guid.NewGuid()}}","state":"firing"}""");

        var result = RuleReferenceResolver.FilterEvaluable(new[] { parent, child });

        result.Should().ContainSingle().Which.Should().Be(parent);
    }

    [NativeFact]
    public void Alert_state_referencing_an_enabled_rule_outside_the_batch_kept()
    {
        var parentId = Guid.NewGuid();
        var child = MakeRule(Guid.NewGuid(), AlertConditionType.AlertState,
            $$"""{"schema_version":2,"alert_id":"{{parentId}}","state":"firing"}""");

        RuleReferenceResolver.FilterEvaluable(new[] { child }, enabledIds: new HashSet<Guid> { parentId, child.Id })
            .Should().ContainSingle().Which.Should().Be(child);
    }

    [NativeFact]
    public void Nested_alert_state_inside_composite_excludes_chain_when_unresolved()
    {
        var orphan = Guid.NewGuid();
        var json = $$"""
        {
          "schema_version": 2,
          "operator": "and",
          "conditions": [
            { "type": "threshold", "threshold": { "operator": ">", "value": 180 } },
            { "type": "alert_state", "alert_state": { "alert_id": "{{orphan}}", "state": "firing" } }
          ]
        }
        """;
        var rule = MakeRule(Guid.NewGuid(), AlertConditionType.Composite, json);

        RuleReferenceResolver.FilterEvaluable(new[] { rule })
            .Should().BeEmpty();
    }

    [NativeFact]
    public void Nested_alert_state_inside_sustained_kept_when_resolved()
    {
        var parentId = Guid.NewGuid();
        var parent = MakeRule(parentId, AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""");
        var json = $$"""
        {
          "schema_version": 2,
          "minutes": 15,
          "child": { "type": "alert_state", "alert_state": { "alert_id": "{{parentId}}", "state": "firing" } }
        }
        """;
        var child = MakeRule(Guid.NewGuid(), AlertConditionType.Sustained, json);

        RuleReferenceResolver.FilterEvaluable(new[] { parent, child })
            .Should().HaveCount(2);
    }

    [NativeFact]
    public void Self_reference_treated_as_evaluable()
    {
        var id = Guid.NewGuid();
        var rule = MakeRule(id, AlertConditionType.AlertState,
            $$"""{"schema_version":2,"alert_id":"{{id}}","state":"firing"}""");

        RuleReferenceResolver.FilterEvaluable(new[] { rule })
            .Should().ContainSingle().Which.Should().Be(rule);
    }

    [NativeFact]
    public void Malformed_json_does_not_drop_rule()
    {
        var rule = MakeRule(Guid.NewGuid(), AlertConditionType.Composite, "{ broken json");

        RuleReferenceResolver.FilterEvaluable(new[] { rule })
            .Should().ContainSingle().Which.Should().Be(rule);
    }

    [NativeFact]
    public void Missing_targets_are_the_leaves_that_name_no_rule_of_the_tenant()
    {
        var (self, present, gone) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        string Leaf(Guid id) => $$"""{ "type": "alert_state", "alert_state": { "alert_id": "{{id}}", "state": "firing" } }""";
        var body = $$"""{ "schema_version": 2, "operator": "or", "conditions": [{{Leaf(self)}}, {{Leaf(present)}}, {{Leaf(gone)}}] }""";

        var missing = RuleReferenceResolver.MissingTargets(self, AlertConditionType.Composite, body, new HashSet<Guid> { present });

        var issue = missing.Should().ContainSingle().Subject;
        (issue.Scope, issue.Reason, issue.Field).Should().Be(("condition", "not_found", "alert_id"));
        issue.Path.Should().Contain("[2]");
    }

    [NativeFact]
    public void A_body_the_engine_cannot_read_has_no_missing_targets()
    {
        RuleReferenceResolver.MissingTargets(null, AlertConditionType.Composite, "{ broken json", new HashSet<Guid>())
            .Should().BeEmpty();
    }

    [NativeFact]
    public void Order_preserved()
    {
        var a = MakeRule(Guid.NewGuid(), AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""");
        var b = MakeRule(Guid.NewGuid(), AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""");
        var c = MakeRule(Guid.NewGuid(), AlertConditionType.AlertState,
            $$"""{"schema_version":2,"alert_id":"{{a.Id}}","state":"firing"}""");

        var result = RuleReferenceResolver.FilterEvaluable(new[] { a, b, c });

        result.Select(r => r.Id).Should().Equal(a.Id, b.Id, c.Id);
    }

    [NativeTheory]
    [InlineData("""{"schema_version":2,"operator":"and"}""")]
    [InlineData("""{"schema_version":2,"operator":"and","conditions":[null]}""")]
    [InlineData("""{"schema_version":2,"operator":"and","conditions":[{"alert_state":{"state":"firing"}}]}""")]
    [InlineData("""{"schema_version":2,"operator":"and","conditions":[{"type":"sustained","sustained":{"minutes":5}}]}""")]
    public void Malformed_stored_composite_is_left_for_the_engine_to_skip(string json)
    {
        var bad = MakeRule(Guid.NewGuid(), AlertConditionType.Composite, json);
        var ok = MakeRule(Guid.NewGuid(), AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""");

        RuleReferenceResolver.FilterEvaluable(new[] { bad, ok })
            .Should().Equal(bad, ok);
    }

    [NativeFact]
    public void An_alert_state_in_the_auto_resolve_tree_does_not_drop_the_rule()
    {
        var rule = MakeRule(Guid.NewGuid(), AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":180}""") with
        {
            AutoResolveEnabled = true,
            AutoResolveParams = $$$"""{"schema_version":2,"type":"alert_state","alert_state":{"alert_id":"{{{Guid.NewGuid()}}}","state":"firing"}}""",
        };

        RuleReferenceResolver.FilterEvaluable(new[] { rule }).Should().Equal(rule);
    }

    [NativeFact]
    public void A_body_that_does_not_read_names_no_reference()
    {
        // Evaluation rejects the rule; this filter only drops references that do not resolve.
        var rule = MakeRule(Guid.NewGuid(), AlertConditionType.AlertState, """{"schema_version":2,"alert_id":"garbage","state":"active"}""");

        RuleReferenceResolver.FilterEvaluable(new[] { rule }).Should().ContainSingle();
    }

    private static AlertRuleSnapshot MakeRule(Guid id, AlertConditionType type, string json) =>
        new(Id: id,
            TenantId: Guid.NewGuid(),
            Name: "test",
            ConditionType: type,
            ConditionParams: json,
            Severity: AlertRuleSeverity.Warning,
            ClientConfiguration: "{}",
            SortOrder: 0,
            AutoResolveEnabled: false,
            AutoResolveParams: null);

    [NativeFact]
    public void Each_auto_resolve_and_smart_snooze_leaf_that_names_a_deleted_rule_is_an_issue_of_its_tree()
    {
        var (deleted, stored) = (Guid.NewGuid(), Guid.NewGuid());

        RuleReferenceResolver.MissingAuxiliaryTargets(AlertStateTrees.NotFiring(deleted), AlertStateTrees.Snoozing(deleted), id => id == deleted)
            .Should().Equal(
                new RustValidationIssue("auto_resolve", "auto_resolve[0].alert_state", "not_found", "alert_id"),
                new RustValidationIssue("snooze", "snooze[0].not[0].alert_state", "not_found", "alert_id"));
        RuleReferenceResolver.MissingAuxiliaryTargets(AlertStateTrees.NotFiring(stored), AlertStateTrees.Snoozing(stored), id => id == deleted)
            .Should().BeEmpty();
    }

    /// <summary>With <c>not</c> over the deleted rule, a tree still used would close the alert as it opens.</summary>
    [NativeFact]
    public void A_tree_reads_a_deleted_rule_when_any_of_its_leaves_names_one()
    {
        var (deleted, stored) = (Guid.NewGuid(), Guid.NewGuid());
        string Leaf(Guid id) => $$$"""{"type":"alert_state","alert_state":{"alert_id":"{{{id}}}","state":"firing"}}""";
        const string glucose = """{"type":"threshold","threshold":{"operator":">","value":90}}""";
        bool Reads(params string[] leaves) => RuleReferenceResolver.ReadsDeletedRule(
            RuleTrees.AutoResolveLeaves(
                $$$"""{"schema_version":2,"type":"composite","composite":{"operator":"and","conditions":[{{{string.Join(",", leaves)}}}]}}"""),
            new HashSet<Guid> { deleted });

        Reads(Leaf(stored), Leaf(deleted)).Should().BeTrue();
        Reads(Leaf(stored), glucose).Should().BeFalse();
        Reads(glucose).Should().BeFalse();
    }

    [NativeFact]
    public void A_leaf_that_names_no_rule_has_no_missing_target()
    {
        const string glucose = """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":90}}""";

        RuleReferenceResolver.MissingAuxiliaryTargets(
                glucose, $$$"""{"snooze":{"smartSnooze":true,"conditions":[{{{glucose}}}]}}""", _ => true)
            .Should().BeEmpty();
    }

    [NativeFact]
    public void Snooze_conditions_and_auto_resolve_trees_the_rule_does_not_use_name_nothing()
    {
        RuleReferenceResolver.AuxiliaryTargets(null, AlertStateTrees.Snoozing(Guid.NewGuid(), smart: false)).Should().BeEmpty();
        RuleReferenceResolver.AuxiliaryTargets(null, null).Should().BeEmpty();
        RuleReferenceResolver.AuxiliaryTargets("{ not json", "{ not json").Should().BeEmpty();
    }
}
