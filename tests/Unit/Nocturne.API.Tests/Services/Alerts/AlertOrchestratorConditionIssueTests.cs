using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The shapes the setup wizard stored before the alerts redesign (issue #853) cannot be evaluated,
/// so evaluation reports every problem with a rule's conditions.
/// </summary>
[Trait("Category", "Unit")]
public class AlertOrchestratorConditionIssueTests
{
    // Evaluation must not wait on a notice's delivery; this is how long it has, part of the assertion, not a hang guard.
    private static readonly TimeSpan MustNotWaitLongerThan = TimeSpan.FromSeconds(10);

    private static readonly Guid Tenant = Guid.Parse("85385385-0000-7000-8000-0000000000aa");
    private static readonly Guid RuleId = Guid.Parse("85385385-0000-7000-8000-0000000000a1");
    private static readonly DateTime Now = new(2026, 10, 22, 8, 0, 0, DateTimeKind.Utc);

    private const string WizardUrgentLow = """{"schema_version": 2, "threshold": 54, "direction": "below"}""";
    private const string WizardSensorLost = """{"schema_version": 2, "minutes": 15}""";

    private static SensorContext Reading(decimal mgdl, DateTime? lastReadingAt = null) => new()
    {
        LatestValue = mgdl,
        LatestTimestamp = lastReadingAt ?? Now,
        TrendRate = 0,
        LastReadingAt = lastReadingAt ?? Now,
    };

    /// <summary>A stored rule body evaluated as its root node, as the engine reads it.</summary>
    private static bool Evaluate(AlertConditionType type, string conditionParams, SensorContext context)
    {
        var node = RustEnvelopeMapper.ParseJson(
            RustEnvelopeMapper.WrapPayload(AlertConditionTypeNames.ToWireString(type), conditionParams));
        var errors = new AlertEngineErrors(new TestMeterFactory(), TimeProvider.System);
        return RustAuxiliaryEvaluation.EvaluateNode(
            errors, RuleId, node, "condition", context, Now, ConditionTimers.None).Value!.Value;
    }

    [NativeFact]
    public void A_wizard_urgent_low_cannot_be_evaluated()
    {
        var act = () => Evaluate(AlertConditionType.Threshold, WizardUrgentLow, Reading(40));
        act.Should().Throw<RustAlertEngineException>().WithMessage("*field_missing*(field 'value')*");
        Evaluate(AlertConditionType.Threshold, """{"schema_version": 2, "operator": "<", "value": 54}""", Reading(40))
            .Should().BeTrue("the shape the repair gives it fires");
    }

    [NativeFact]
    public void A_wizard_signal_loss_cannot_be_evaluated()
    {
        var gap = Reading(120, lastReadingAt: Now.AddHours(-3));

        var act = () => Evaluate(AlertConditionType.SignalLoss, WizardSensorLost, gap);
        act.Should().Throw<RustAlertEngineException>().WithMessage("*field_missing*(field 'timeout_minutes')*");
        Evaluate(AlertConditionType.SignalLoss, """{"schema_version": 2, "timeout_minutes": 15}""", gap)
            .Should().BeTrue("the shape the repair gives it fires");
    }

    [NativeFact]
    public void A_wizard_urgent_low_is_one_a_save_would_reject()
    {
        new AlertRuleConditionValidator()
            .Validate(AlertConditionType.Threshold, WizardUrgentLow, false, null, null, null)
            .Select(i => i.Reason)
            .Should().Contain("field_missing");
    }

    [Fact]
    public async Task A_rule_with_conditions_a_save_would_reject_is_reported_once_per_version()
    {
        var harness = new Harness();
        harness.Validator
            .Setup(v => v.Validate(AlertConditionType.Threshold, It.IsAny<string>(), false, null, "{}", It.IsAny<AlertRenotify?>()))
            .Returns([new RustValidationIssue("condition", "threshold", "field_missing", "value")]);

        var rule = Rule(WizardUrgentLow);
        await harness.EvaluateAsync(rule);
        await harness.EvaluateAsync(rule);
        await harness.EvaluateAsync(rule);

        harness.Logger.Warnings.Should().ContainSingle()
            .Which.Should().Contain(RuleId.ToString()).And.Contain("field_missing (value)");
        harness.Engine.Verify(
            e => e.EvaluateRuleAsync(It.IsAny<AlertRuleSnapshot>(), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3), "a reported rule still evaluates");

        await harness.EvaluateAsync(Rule("""{"schema_version": 2, "threshold": 55, "direction": "below"}"""));
        harness.Logger.Warnings.Should().HaveCount(2, "an edited condition is a new version");
    }

    [NativeFact]
    public async Task A_rule_the_reference_filter_drops_is_still_reported()
    {
        var harness = new Harness();
        harness.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([new RustValidationIssue("condition", "alert_state", "invalid_field", "alert_id")]);

        await harness.EvaluateAsync(Rule(
            """{"schema_version": 2, "alert_id": "00000000-0000-0000-0000-0000000000aa", "state": "firing"}""",
            AlertConditionType.AlertState));

        harness.Logger.Warnings.Should().ContainSingle().Which.Should().Contain("invalid_field (alert_id)");
        harness.Engine.Verify(
            e => e.EvaluateRuleAsync(It.IsAny<AlertRuleSnapshot>(), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()),
            Times.Never, "a rule naming no enabled rule is not evaluated");
    }

    [Fact]
    public async Task A_rule_with_no_issues_is_not_reported()
    {
        var harness = new Harness();
        harness.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);

        await harness.EvaluateAsync(Rule("""{"schema_version": 2, "operator": "<", "value": 54}"""));

        harness.Logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_tree_that_fails_evaluation_is_checked_once_like_any_other()
    {
        var harness = new Harness();
        harness.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([new RustValidationIssue("condition", "composite", "field_missing", "operator")]);
        const string operatorless = """{"schema_version": 2, "conditions": [{"type": "threshold", "threshold": {"operator": "<", "value": 70}}]}""";

        await harness.EvaluateAsync(Rule(operatorless, AlertConditionType.Composite));

        harness.Validator.Verify(
            v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()),
            Times.Once);
    }

    [Fact]
    public async Task A_failing_issue_check_stops_no_rule_evaluating()
    {
        var harness = new Harness();
        harness.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);
        harness.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), WizardUrgentLow, It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Throws(new RustAlertEngineException("validator failed"));
        var first = Rule(WizardUrgentLow);
        var second = Rule("""{"schema_version": 2, "operator": "<", "value": 54}""") with
        {
            Id = Guid.Parse("85385385-0000-7000-8000-0000000000a2"),
        };

        await harness.EvaluateAsync(first, second);

        harness.Engine.Verify(
            e => e.EvaluateRuleAsync(It.Is<AlertRuleSnapshot>(r => r.Id == first.Id), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()),
            Times.Once, "the rule whose check failed still evaluates");
        harness.Engine.Verify(
            e => e.EvaluateRuleAsync(It.Is<AlertRuleSnapshot>(r => r.Id == second.Id), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        harness.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task A_defect_in_the_issue_check_is_not_swallowed()
    {
        var harness = new Harness();
        var defect = new InvalidOperationException("a second operation was started on this context");
        harness.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Throws(defect);

        var act = () => harness.EvaluateAsync(Rule(WizardUrgentLow));

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task Evaluation_over_a_rule_whose_body_cannot_be_evaluated_records_and_sends_nothing()
    {
        var harness = new Harness();
        harness.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([new RustValidationIssue("condition", "threshold", "field_missing", "value")]);
        harness.Delivery
            .Setup(d => d.DispatchAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource().Task);

        var evaluation = harness.EvaluateAsync(Rule(WizardUrgentLow));

        (await Task.WhenAny(evaluation, Task.Delay(MustNotWaitLongerThan))).Should().BeSameAs(evaluation,
            "evaluation of a reading never waits on the notice's delivery");
        await evaluation;
        harness.Delivery.VerifyNoOtherCalls();
        harness.NoticeRows.VerifyNoOtherCalls();
        harness.Logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task An_evaluation_that_read_an_anchor_ahead_of_the_clock_reports_it()
    {
        var harness = new Harness();
        IReadOnlyList<ClockAnomaly> anomalies = [new("last_reading_at", TimeSpan.FromHours(1))];
        harness.Engine
            .Setup(e => e.EvaluateRuleAsync(It.IsAny<AlertRuleSnapshot>(), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertEngineEvaluation { ConditionUnknown = true, ClockAnomalies = anomalies });

        await harness.EvaluateAsync(Rule("""{"schema_version":2,"timeout_minutes":20}""", AlertConditionType.SignalLoss));

        harness.ClockNotice.Verify(n => n.ReportAsync(
            It.IsAny<SensorContext>(),
            It.Is<IReadOnlyCollection<ClockAnomaly>>(a => a.SequenceEqual(anomalies)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The notice stands until the clock has passed what is ahead, so it needs the largest of them.</summary>
    [Theory]
    [InlineData(10, 60)]
    [InlineData(60, 10)]
    public async Task Of_two_rules_that_read_one_fact_ahead_of_the_clock_the_one_further_ahead_is_reported(int first, int second)
    {
        var harness = new Harness();
        static AlertEngineEvaluation Ahead(int minutes) =>
            new() { ConditionUnknown = true, ClockAnomalies = [new("state_span", TimeSpan.FromMinutes(minutes))] };
        harness.Engine
            .SetupSequence(e => e.EvaluateRuleAsync(It.IsAny<AlertRuleSnapshot>(), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Ahead(first))
            .ReturnsAsync(Ahead(second));
        var rule = Rule("""{"schema_version":2,"timeout_minutes":20}""", AlertConditionType.SignalLoss);

        await harness.EvaluateAsync(CancellationToken.None, rule, rule with { Id = Guid.NewGuid() });

        harness.ClockNotice.Verify(n => n.ReportAsync(
            It.IsAny<SensorContext>(),
            It.Is<IReadOnlyCollection<ClockAnomaly>>(a => a.Single().Ahead == TimeSpan.FromMinutes(60)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_failing_clock_notice_does_not_fail_the_pass()
    {
        var harness = new Harness();
        harness.ClockNotice
            .Setup(n => n.ReportAsync(It.IsAny<SensorContext>(), It.IsAny<IReadOnlyCollection<ClockAnomaly>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store down"));

        var pass = () => harness.EvaluateAsync(Rule("""{"schema_version":2,"timeout_minutes":20}""", AlertConditionType.SignalLoss));

        await pass.Should().NotThrowAsync();
        harness.Engine.Verify(e => e.EvaluateRuleAsync(It.IsAny<AlertRuleSnapshot>(), It.IsAny<SensorContext>(),
            It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_pass_cancelled_during_a_rule_stops_without_an_error_and_evaluates_no_further_rule()
    {
        var harness = new Harness();
        harness.Validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);
        using var shutdown = new CancellationTokenSource();
        var first = Rule("""{"schema_version": 2, "operator": "<", "value": 54}""");
        var second = first with { Id = Guid.Parse("85385385-0000-7000-8000-0000000000a2") };
        harness.Engine
            .Setup(e => e.EvaluateRuleAsync(It.Is<AlertRuleSnapshot>(r => r.Id == first.Id), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async (AlertRuleSnapshot _, SensorContext _, AlertEngineOptions _, CancellationToken ct) =>
            {
                await shutdown.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return new AlertEngineEvaluation();
            });

        var pass = () => harness.EvaluateAsync(shutdown.Token, first, second);

        await pass.Should().ThrowAsync<OperationCanceledException>();
        harness.OrchestratorLogger.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
        harness.Engine.Verify(
            e => e.EvaluateRuleAsync(It.Is<AlertRuleSnapshot>(r => r.Id == second.Id), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static AlertRuleSnapshot Rule(string conditionParams, AlertConditionType type = AlertConditionType.Threshold) =>
        new(RuleId, Tenant, "Urgent Low", type, conditionParams,
            AlertRuleSeverity.Critical, "{}", 0, false, null);

    private sealed class Harness
    {
        public Mock<IAlertEvaluationEngine> Engine { get; } = new();
        public Mock<IAlertRuleConditionValidator> Validator { get; } = new();
        public ListLogger<UnevaluableRuleNotice> Logger { get; } = new();
        public Mock<IAlertRepository> NoticeRows { get; } = new();
        public Mock<IAlertDeliveryService> Delivery { get; } = new();
        public Mock<IClockAnomalyNotice> ClockNotice { get; } = new();
        public ListLogger<AlertOrchestrator> OrchestratorLogger { get; } = new();

        private readonly AlertOrchestrator _orchestrator;

        public Harness()
        {
            Engine
                .Setup(e => e.EvaluateRuleAsync(It.IsAny<AlertRuleSnapshot>(), It.IsAny<SensorContext>(),
                    It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AlertEngineEvaluation());

            var tenant = SettableTenantAccessor.Resolved(Tenant);

            var enricher = new Mock<ISensorContextEnricher>();
            enricher
                .Setup(x => x.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SensorContext c, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) => c);

            var notice = new UnevaluableRuleNotice(
                NoticeRows.Object,
                Mock.Of<IAlertRuleRepository>(),
                tenant,
                Delivery.Object,
                enricher.Object,
                Mock.Of<IExcursionResolutionHandler>(),
                new ConditionVersionLog(),
                Validator.Object,
                Mock.Of<IStateSpanService>(),
                TimeProvider.System,
                Logger);

            _orchestrator = new AlertOrchestrator(
                Engine.Object,
                StoredSupersession.Of(AlertSupersession.None),
                new AlertRuleEvaluationGate(),
                new AlertRuleDecisions(TimeProvider.System),
                tenant,
                enricher.Object,
                Mock.Of<IExcursionOpenedHandler>(),
                Mock.Of<IExcursionResolutionHandler>(),
                notice,
                ClockNotice.Object,
                Mock.Of<IAlertSupersessionCheck>(),
                Mock.Of<IAcknowledgementEndedHandler>(),
                OrchestratorLogger);
        }

        public Task EvaluateAsync(params AlertRuleSnapshot[] rules) => EvaluateAsync(CancellationToken.None, rules);

        public Task EvaluateAsync(CancellationToken ct, params AlertRuleSnapshot[] rules) =>
            _orchestrator.EvaluateRulesAsync(rules, rules.Select(r => r.Id).ToHashSet(), Reading(40), readAt: 1, runsAgain: false, ct);
    }
}
