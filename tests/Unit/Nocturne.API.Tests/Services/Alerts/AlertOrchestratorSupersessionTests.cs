using FluentAssertions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A pass sends the engine the stored relation and the open set (docs/alerts/engine-semantics.md
/// §6.5.6), evaluates a rule after the rules that supersede it, and adds each opening of the pass to
/// the open set, so an opening silences the rules after it on the same reading.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AlertOrchestratorSupersessionTests
{
    private static readonly Guid Tenant = Guid.Parse("35993599-0000-7000-8000-0000000000aa");
    private static readonly DateTime At = new(2026, 11, 22, 9, 0, 0, DateTimeKind.Utc);
    private static readonly AlertRuleSnapshot Lower = Rule("low");
    private static readonly AlertRuleSnapshot Higher = Rule("urgent low");
    private static readonly AlertRuleSnapshot Mutable = Rule("low too", AlertRuleSeverity.Warning);

    private readonly List<(Guid Rule, IReadOnlySet<Guid> Open, IReadOnlySet<Guid> Muted)> _evaluated = [];
    private readonly HashSet<Guid> _closing = [];
    private readonly HashSet<Guid> _resuming = [];
    private readonly Dictionary<Guid, ExcursionTransition> _autoResolving = [];
    private readonly Mock<IExcursionResolutionHandler> _resolution = new();
    private readonly Mock<IAlertSupersessionCheck> _check = new();
    private readonly Mock<IExcursionOpenedHandler> _opened = new();

    private static AlertRuleSnapshot Rule(string name, AlertRuleSeverity severity = AlertRuleSeverity.Critical) =>
        new(Guid.NewGuid(), Tenant, name, AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
            severity, "{}", 0, AutoResolveEnabled: false, AutoResolveParams: null);

    private AlertOrchestrator Orchestrator(AlertSupersession stored)
    {
        var engine = new Mock<IAlertEvaluationEngine>();
        engine
            .Setup(e => e.EvaluateRuleAsync(It.IsAny<AlertRuleSnapshot>(), It.IsAny<SensorContext>(),
                It.IsAny<AlertEngineOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AlertRuleSnapshot rule, SensorContext _, AlertEngineOptions options, CancellationToken _) =>
            {
                _evaluated.Add((rule.Id, options.Supersession!.Open, options.Supersession.Muted));
                return new AlertEngineEvaluation
                {
                    Transition = _closing.Contains(rule.Id)
                        ? new ExcursionTransition(ExcursionTransitionType.ExcursionClosed, Guid.NewGuid())
                        : _resuming.Contains(rule.Id)
                            ? new ExcursionTransition(ExcursionTransitionType.HysteresisResumed, Guid.NewGuid())
                            : new ExcursionTransition(ExcursionTransitionType.ExcursionOpened, Guid.NewGuid(), OwedAt: At),
                    AutoResolveTransition = _autoResolving.GetValueOrDefault(rule.Id),
                };
            });

        var enricher = new Mock<ISensorContextEnricher>();
        enricher
            .Setup(x => x.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorContext c, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) => c);

        return new AlertOrchestrator(
            engine.Object,
            Mock.Of<IAlertRepository>(r => r.GetSupersessionAsync(It.IsAny<CancellationToken>()) == Task.FromResult(stored)),
            new AlertRuleEvaluationGate(),
            new AlertRuleDecisions(TimeProvider.System),
            SettableTenantAccessor.Resolved(Tenant),
            enricher.Object,
            _opened.Object,
            _resolution.Object,
            Mock.Of<IUnevaluableRuleNotice>(),
            Mock.Of<IClockAnomalyNotice>(),
            _check.Object,
            Mock.Of<IAcknowledgementEndedHandler>(),
            new ListLogger<AlertOrchestrator>());
    }

    private static AlertSupersession Relation(params Guid[] open) => Relation(Higher, open);

    private static AlertSupersession Relation(AlertRuleSnapshot higher, params Guid[] open) =>
        new(new Dictionary<Guid, IReadOnlyList<Guid>> { [higher.Id] = [Lower.Id] },
            new[] { higher, Lower }.ToDictionary(r => r.Id, r => r.Severity),
            open.ToHashSet(), new HashSet<Guid>());

    private Task PassAsync(AlertOrchestrator orchestrator, params AlertRuleSnapshot[] rules) =>
        PassAsync(orchestrator, new HashSet<DndScope>(), rules);

    private static Task PassAsync(
        AlertOrchestrator orchestrator, IReadOnlySet<DndScope> dnd, params AlertRuleSnapshot[] rules) =>
        orchestrator.EvaluateRulesAsync(
            rules, rules.Select(r => r.Id).ToHashSet(),
            CanonicalAlertEvaluator.ContextFor(new SensorGlucose { Timestamp = At, CreatedAt = At, Mgdl = 50 }, default)
                with
            { ActiveDndScopes = dnd },
            readAt: 1, runsAgain: false, CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_opening_Do_Not_Disturb_mutes_is_open_and_muted_for_the_rules_after_it(bool dnd)
    {
        await PassAsync(
            Orchestrator(Relation(Mutable)), dnd ? new HashSet<DndScope> { DndScope.All } : new HashSet<DndScope>(),
            Lower, Mutable);

        _evaluated[1].Open.Should().BeEquivalentTo([Mutable.Id]);
        _evaluated[1].Muted.Should().BeEquivalentTo(dnd ? [Mutable.Id] : Array.Empty<Guid>());
    }

    [Fact]
    public async Task An_opening_that_pierces_Do_Not_Disturb_is_not_muted()
    {
        await PassAsync(Orchestrator(Relation()), new HashSet<DndScope> { DndScope.All }, Lower, Higher);

        _evaluated[1].Open.Should().BeEquivalentTo([Higher.Id]);
        _evaluated[1].Muted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rule_is_evaluated_after_the_rule_that_supersedes_it_and_reads_its_opening()
    {
        await PassAsync(Orchestrator(Relation()), Lower, Higher);

        _evaluated.Select(e => e.Rule).Should().Equal(Higher.Id, Lower.Id);
        _evaluated[0].Open.Should().BeEmpty();
        _evaluated[1].Open.Should().BeEquivalentTo([Higher.Id]);
    }

    [Fact]
    public async Task A_close_in_the_pass_leaves_the_open_set_for_the_rules_after_it()
    {
        _closing.Add(Higher.Id);

        await PassAsync(Orchestrator(Relation(Higher.Id)), Lower, Higher);

        _evaluated[0].Open.Should().BeEquivalentTo([Higher.Id]);
        _evaluated[1].Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pass_that_closed_an_excursion_runs_the_check_once()
    {
        _closing.Add(Higher.Id);
        _closing.Add(Lower.Id);

        await PassAsync(Orchestrator(Relation(Higher.Id)), Lower, Higher);

        _check.Verify(c => c.CheckAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_pass_that_resumed_an_excursion_from_hysteresis_runs_the_check()
    {
        _resuming.Add(Lower.Id);

        await PassAsync(Orchestrator(Relation()), Lower);

        _check.Verify(c => c.CheckAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_pass_that_only_opened_runs_no_check()
    {
        await PassAsync(Orchestrator(Relation()), Lower, Higher);

        _check.Verify(c => c.CheckAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Without_a_relation_the_given_order_is_kept()
    {
        await PassAsync(Orchestrator(AlertSupersession.None), Lower, Higher);

        _evaluated.Select(e => e.Rule).Should().Equal(Lower.Id, Higher.Id);
    }

    /// <summary>
    /// A low that auto-resolves on this reading stops sounding now, with its reason, and no longer
    /// silences the rules after it.
    /// </summary>
    [Fact]
    public async Task An_auto_resolve_in_the_pass_is_closed_at_once_and_leaves_the_open_set()
    {
        var closed = new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, Guid.NewGuid(), ExcursionCloseReason.AutoResolve);
        _autoResolving[Higher.Id] = closed;

        await PassAsync(Orchestrator(Relation(Higher.Id)), Lower, Higher);

        _resolution.Verify(h => h.HandleClosedAsync(closed, Tenant, It.IsAny<CancellationToken>()), Times.Once);
        _evaluated[1].Open.Should().BeEmpty();
        _check.Verify(c => c.CheckAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A late opening whose excursion has ended is settled without a send, so only one that is not late
    /// reaches anybody when its own evaluation has already closed it.
    /// </summary>
    [Fact]
    public async Task An_opening_its_own_evaluation_auto_resolved_is_handed_over_as_not_late()
    {
        _autoResolving[Lower.Id] = new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, Guid.NewGuid(), ExcursionCloseReason.AutoResolve);

        await PassAsync(Orchestrator(AlertSupersession.None), Lower);

        _opened.Verify(h => h.HandleOpenedAsync(
            Lower, It.IsAny<Guid>(), At, It.IsAny<SensorContext>(), Tenant, false,
            It.IsAny<IReadOnlyList<AlertMetPoint>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
