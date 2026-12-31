using Nocturne.API.Tests.TestDoubles;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// <see cref="AlertReplayResult.TruthsByRule"/>: the truth of every condition of a replayed rule, and a replay
/// without some of the rules.
/// </summary>
[Trait("Category", "Unit")]
public class AlertReplayServiceTruthsTests
{
    private static readonly RuleScopeClassifier ScopeClassifier = new(NullLogger<RuleScopeClassifier>.Instance);
    private readonly Mock<IAlertRepository> _alertRepository = new();
    private readonly Mock<IAlertRuleRepository> _ruleRepository = new();
    private readonly Mock<IDndWindowRepository> _dndWindows = new();
    private readonly Mock<ITenantAlertSettingsRepository> _alertSettings = new();
    private readonly Mock<ISensorGlucoseRepository> _glucoseRepository = new();
    private readonly ITenantAccessor _tenantAccessor;
    private readonly Mock<IIobCalculator> _iobCalculator = new();
    private readonly Mock<ICobCalculator> _cobCalculator = new();
    private readonly Mock<ITreatmentService> _treatmentService = new();
    private readonly Mock<IBolusRepository> _bolusRepository = new();
    private readonly Mock<ICarbIntakeRepository> _carbIntakeRepository = new();
    private readonly Mock<IDeviceEventRepository> _deviceEventRepository = new();
    private readonly Mock<IPumpSnapshotRepository> _pumpSnapshotRepository = new();
    private readonly Mock<IApsSnapshotRepository> _apsSnapshotRepository = new();
    private readonly Mock<ITempBasalRepository> _tempBasalRepository = new();
    private readonly Mock<IUploaderSnapshotRepository> _uploaderSnapshotRepository = new();
    private readonly Mock<IStateSpanService> _stateSpanService = new();
    private readonly AlertReplayService _sut;

    private readonly Guid _tenantId = Guid.NewGuid();

    public AlertReplayServiceTruthsTests()
    {
        _ruleRepository.Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>());
        _tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);
        _glucoseRepository
            .Setup(r => r.GetHiddenAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        // The repo never returns null; default the DND-window fetch to empty (no DND).
        _dndWindows
            .Setup(r => r.GetReceivedByAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<DndWindowSnapshot>());

        var enricherDeps = new SensorContextEnricherDependencies(
            new IobCobReader(_iobCalculator.Object, _cobCalculator.Object, _bolusRepository.Object,
                _tempBasalRepository.Object, _carbIntakeRepository.Object, Mock.Of<ITherapyTimelineResolver>(), MockBasalSegments.None().Object, ExtendedBolusSchedules.Of(MockBasalSegments.None().Object), MockStateSpans.Empty().Object, Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(),
                TestTenantCache.Create(partition: null), new ScheduleConvention(), new CategoryReadContext(), TimeProvider.System, NullLogger<IobCobReader>.Instance),
            _iobCalculator.Object,
            _cobCalculator.Object,
            _treatmentService.Object,
            _deviceEventRepository.Object,
            _pumpSnapshotRepository.Object,
            _apsSnapshotRepository.Object,
            Nocturne.API.Tests.TestDoubles.CurrentBasalReaders.Over(Nocturne.API.Tests.TestDoubles.InsulinDeliveryReaders.Over(_tempBasalRepository.Object), _apsSnapshotRepository.Object),
            _uploaderSnapshotRepository.Object,
            _stateSpanService.Object,
            _alertRepository.Object,
            DoNotDisturbNows.Over(_alertSettings.Object, _dndWindows.Object),
            new Mock<Nocturne.Core.Contracts.Profiles.Resolvers.ITargetRangeResolver>().Object,
            new Mock<Nocturne.Core.Contracts.Profiles.Resolvers.IProfileActivationResolver>().Object,
            new Mock<Nocturne.Core.Contracts.Profiles.Resolvers.ITherapySettingsResolver>().Object,
            new Mock<Nocturne.Core.Contracts.Sleep.ISleepService>().Object,
            new Mock<Nocturne.Core.Contracts.Repositories.ITrackerRepository>().Object,
            new Mock<Nocturne.API.Services.Devices.IReservoirEstimationService>().Object,
            Mock.Of<Nocturne.Core.Contracts.V4.Repositories.ISensorStateReportRepository>(),
            Mock.Of<Nocturne.Core.Contracts.Glucose.ICanonicalGlucoseService>(),
            Nocturne.API.Tests.TestDoubles.InsulinDeliveryReaders.Over(),
            Mock.Of<Nocturne.Core.Contracts.Health.IFluidIntakeService>(),

            Options.Create(new AlertEvaluationOptions()));
        var enricher = new SensorContextEnricher(
            enricherDeps,
            new ServiceCollection().BuildServiceProvider(),
            TimeProvider.System,
            NullLogger<SensorContextEnricher>.Instance);

        _sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object,
            _dndWindows.Object,
            _glucoseRepository.Object,
            enricher,
            _tenantAccessor,
            Options.Create(new AlertEvaluationOptions()),
            new RustAlertReplayEngine(new AlertEngineErrors(
                new Nocturne.API.Tests.Services.BackgroundServices.TestMeterFactory(), TimeProvider.System)),
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()),
            Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(),
            TimeProvider.System);
    }

    private static AlertRuleSnapshot ThresholdRule(Guid id, string @operator, decimal value) =>
        new(id, Guid.NewGuid(), $"{@operator}{value}", AlertConditionType.Threshold,
            $$"""{"schema_version":2,"operator":"{{@operator}}","value":{{value}}}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);

    private static AlertRuleSnapshot CompositeAndOfTwoThresholds(
        Guid id, string operator1, decimal value1, string operator2, decimal value2)
    {
        string Leaf(string op, decimal val) =>
            "{\"type\":\"threshold\",\"threshold\":{\"operator\":\"" + op + "\",\"value\":" + val + "}}";
        var paramsJson = "{\"schema_version\":2,\"operator\":\"and\",\"conditions\":[" + Leaf(operator1, value1)
            + "," + Leaf(operator2, value2) + "]}";
        return new(id, Guid.NewGuid(), "and-of-two", AlertConditionType.Composite,
            paramsJson, AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);
    }

    private static SensorGlucose Reading(DateTime at, double mgdl) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = at,
        CreatedAt = at,
        Mgdl = mgdl,
    };

    [NativeFact]
    public async Task SingleThresholdLeaf_FalseThenTrueThenFalse_RecordsThreeTransitions()
    {
        var ruleId = Guid.NewGuid();
        var rule = ThresholdRule(ruleId, "<", 70m);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        // Tick cadence is 5min. Start high (false), drop low at minute 30 (true),
        // recover at minute 60 (false). Provide enough readings on the right cadence
        // so the per-tick snap finds a value.
        var readings = new List<SensorGlucose>();
        for (var minute = 0; minute < 24 * 60; minute += 5)
        {
            double mgdl = minute switch
            {
                >= 60 => 120,
                >= 30 => 60,
                _ => 120,
            };
            readings.Add(Reading(dayStart.AddMinutes(minute), mgdl));
        }

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });
        _glucoseRepository.Setup(g => g.GetAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.TruthsByRule.Should().ContainKey(ruleId);
        var logs = result.TruthsByRule[ruleId];
        logs.Should().HaveCount(1);
        var leaf0 = logs[0];
        leaf0.NodeId.Should().Be(0);
        leaf0.Points.Should().HaveCount(3);
        // Baseline at t0: false (mgdl=120, not below 70).
        leaf0.Points[0].Value.Should().BeFalse();
        leaf0.Points[0].AtMs.Should().Be(new DateTimeOffset(dayStart).ToUnixTimeMilliseconds());
        // Rises to true at minute 30.
        leaf0.Points[1].Value.Should().BeTrue();
        leaf0.Points[1].AtMs.Should().Be(new DateTimeOffset(dayStart.AddMinutes(30)).ToUnixTimeMilliseconds());
        // Falls back to false at minute 60.
        leaf0.Points[2].Value.Should().BeFalse();
        leaf0.Points[2].AtMs.Should().Be(new DateTimeOffset(dayStart.AddMinutes(60)).ToUnixTimeMilliseconds());
    }

    [NativeFact]
    public async Task LeafStableAcrossWindow_RecordsExactlyOneBaselineTransition()
    {
        var ruleId = Guid.NewGuid();
        var rule = ThresholdRule(ruleId, "<", 70m);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        var readings = new List<SensorGlucose>();
        for (var minute = 0; minute < 24 * 60; minute += 5)
        {
            // Always above threshold — leaf is always false.
            readings.Add(Reading(dayStart.AddMinutes(minute), 120));
        }

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });
        _glucoseRepository.Setup(g => g.GetAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        var leaf0 = result.TruthsByRule[ruleId][0];
        leaf0.Points.Should().HaveCount(1);
        leaf0.Points[0].Value.Should().BeFalse();
    }

    [NativeFact]
    public async Task MultipleLeavesInComposite_TrackedIndependently()
    {
        var ruleId = Guid.NewGuid();
        // AND(below 70, above 100).
        var rule = CompositeAndOfTwoThresholds(ruleId, "<", 70m, ">", 100m);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        // Phase A (0-30): mgdl=120 → leaf0 false, leaf1 true.
        // Phase B (30-60): mgdl=60  → leaf0 true,  leaf1 false.
        // Phase C (60+):   mgdl=85  → leaf0 false, leaf1 false.
        var readings = new List<SensorGlucose>();
        for (var minute = 0; minute < 24 * 60; minute += 5)
        {
            double mgdl = minute switch
            {
                >= 60 => 85,
                >= 30 => 60,
                _ => 120,
            };
            readings.Add(Reading(dayStart.AddMinutes(minute), mgdl));
        }

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });
        _glucoseRepository.Setup(g => g.GetAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        var logs = result.TruthsByRule[ruleId];
        logs.Select(l => l.NodeId).Should().Equal(0, 1, 2);
        logs[0].Points.Select(p => p.Value).Should().Equal(false);

        // Below 70: false → true at 30 → false at 60.
        var leaf0 = logs[1];
        leaf0.Points.Select(p => p.Value).Should().Equal(false, true, false);

        // Above 100: true → false at 30. (Stays false for the rest.)
        var leaf1 = logs[2];
        leaf1.Points.Select(p => p.Value).Should().Equal(true, false);
    }

    private static readonly DateTime Start = new(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

    private static AlertRuleSnapshot RuleOf(AlertConditionType type, string payload) =>
        ThresholdRule(Guid.NewGuid(), "<", 70m) with { ConditionType = type, ConditionParams = payload };

    private static AlertRuleSnapshot FiringOf(Guid other) => RuleOf(
        AlertConditionType.AlertState, $$"""{"schema_version":2,"alert_id":"{{other}}","state":"firing"}""");

    private void Stored(AlertRuleSnapshot[] rules, params (int Minute, double Mgdl)[] readings)
    {
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rules);
        _glucoseRepository.Setup(g => g.GetAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync([.. readings.Select(r => Reading(Start.AddMinutes(r.Minute), r.Mgdl))]);
    }

    private Task<AlertReplayResult> ReplayHourAsync(params Guid[] excluded) =>
        _sut.ReplayAsync(null, null, Start, Start.AddHours(1), excluded, CancellationToken.None);

    private static IEnumerable<(double Minute, bool? Value)> Truth(AlertReplayResult result, Guid ruleId) =>
        result.TruthsByRule[ruleId][0].Points.Select(p =>
            ((DateTimeOffset.FromUnixTimeMilliseconds(p.AtMs) - Start).TotalMinutes, p.Unknown ? (bool?)null : p.Value));

    [NativeFact]
    public async Task ForAtLeast_IsNotTrueInAGapWhereNothingEvaluatesTheRule()
    {
        var sustained = RuleOf(AlertConditionType.Sustained,
            """{"schema_version":2,"minutes":15,"child":{"type":"threshold","threshold":{"operator":"<","value":70}}}""");
        Stored([sustained], (0, 65), (5, 65), (40, 80));

        var result = await ReplayHourAsync();

        Truth(result, sustained.Id).Should().Equal((0, false));
        result.TruthsByRule[sustained.Id][1].Points.Select(p => p.Value).Should().Equal(true, false);
    }

    [NativeFact]
    public async Task NotOfAnUnknownFact_IsUnknown_AndARuleThatCannotBeEvaluatedHasNoTruth()
    {
        var noInsulin = RuleOf(AlertConditionType.Not,
            """{"schema_version":2,"child":{"type":"iob","iob":{"operator":">=","value":1}}}""");
        var broken = ThresholdRule(Guid.NewGuid(), "<", 70m) with { ConditionParams = "{}" };
        Stored([noInsulin, broken], (0, 100));

        var result = await ReplayHourAsync();

        Truth(result, noInsulin.Id).Should().Equal((0, null));
        result.TruthsByRule.Should().NotContainKey(broken.Id);
    }

    [NativeFact]
    public async Task AnExcludedRule_NeverFires_AndARuleThatReadsItNeverSeesItFire()
    {
        var low = ThresholdRule(Guid.NewGuid(), "<", 70m);
        var follower = FiringOf(low.Id);
        Stored([low, follower], (0, 100), (5, 60), (10, 60));

        var all = await ReplayHourAsync();
        var without = await ReplayHourAsync(low.Id);

        all.Events.Select(e => e.RuleId).Should().Equal(low.Id, follower.Id);
        Truth(all, follower.Id).Should().Equal((0, false), (5, true));
        without.Events.Should().BeEmpty();
        without.TruthsByRule.Keys.Should().Equal(follower.Id);
        Truth(without, follower.Id).Should().Equal((0, false));
    }

    [NativeFact]
    public async Task AnExcludedRule_SilencesNoOtherRule()
    {
        var low = ThresholdRule(Guid.NewGuid(), "<", 70m);
        var urgent = ThresholdRule(Guid.NewGuid(), "<", 55m) with
        {
            Severity = AlertRuleSeverity.Critical, Supersedes = [low.Id],
        };
        Stored([low, urgent], (0, 100), (5, 50));

        (await ReplayHourAsync()).Events.Single(e => e.RuleId == low.Id).Kind.Should().Be(AlertReplayEventKind.Superseded);
        (await ReplayHourAsync(urgent.Id)).Events.Single().Kind.Should().Be(AlertReplayEventKind.Fired);
    }

    [NativeFact]
    public async Task TheRuleUnderTest_CanBeExcludedToo()
    {
        var low = ThresholdRule(Guid.NewGuid(), "<", 70m);
        var tested = new ReplayRuleOverride(
            Guid.NewGuid(), "Tested", AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":80}""",
            AlertRuleSeverity.Warning, AllowThroughDnd: false, AutoResolveEnabled: false, AutoResolveParams: null);
        Stored([low], (0, 100), (5, 60));

        async Task<IEnumerable<Guid>> Fired(params Guid[] excluded) =>
            (await _sut.ReplayDryRunAsync(null, null, Start, Start.AddHours(1), tested, excluded, CancellationToken.None))
            .Events.Select(e => e.RuleId);

        (await Fired()).Should().Equal(low.Id, tested.Id!.Value);
        (await Fired(tested.Id!.Value)).Should().Equal(low.Id);
    }
}
