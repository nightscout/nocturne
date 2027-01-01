using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data.Services;
using System.Globalization;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Alerts.Corpus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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

[Trait("Category", "Unit")]
public class AlertReplayServiceTests
{
    private static readonly RuleScopeClassifier ScopeClassifier = new(NullLogger<RuleScopeClassifier>.Instance);
    private readonly Mock<Nocturne.Core.Contracts.V4.Repositories.ISensorStateReportRepository> _sensorStates = new() { DefaultValue = DefaultValue.Mock };
    private readonly Mock<IAlertRepository> _alertRepository = new();
    private readonly Mock<IAlertRuleRepository> _ruleRepository = new();
    private readonly Mock<IDndWindowRepository> _dndWindows = new();
    private readonly Mock<ITenantAlertSettingsRepository> _alertSettings = new();
    private readonly Mock<ISensorGlucoseRepository> _glucoseRepository = new();
    private readonly ITenantAccessor _tenantAccessor;
    // Looping-fact mocks plumbed through the real SensorContextEnricher so replay walks
    // the same code path as the live engine. Default-empty Moq returns mean cold-start
    // semantics by default; individual tests override what they care about.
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
    private readonly Mock<Nocturne.Core.Contracts.Repositories.IStateSpanRepository> _suspensionStore = MockStateSpans.Empty();
    private readonly Mock<Nocturne.API.Services.Devices.IReservoirEstimationService> _reservoirEstimation = new();
    private readonly Mock<Nocturne.Core.Contracts.Profiles.Resolvers.ITargetRangeResolver> _targetRanges = new();
    private readonly SensorContextEnricher _enricher;
    private readonly AlertReplayService _sut;

    private readonly Guid _tenantId = Guid.NewGuid();

    public AlertReplayServiceTests()
    {
        _ruleRepository.Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>());
        _tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);
        _glucoseRepository
            .Setup(r => r.GetHiddenAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        // The repo never returns null; default the DND-window fetches to empty (no DND).
        // Tests that exercise scoped suppression override GetReceivedByAsync.
        _dndWindows
            .Setup(r => r.GetReceivedByAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<DndWindowSnapshot>());
        _dndWindows
            .Setup(r => r.GetUnexpiredSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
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
            Nocturne.API.Tests.TestDoubles.CurrentBasalReaders.Over(Nocturne.API.Tests.TestDoubles.InsulinDeliveryReaders.Over(_tempBasalRepository.Object, stateSpans: _suspensionStore.Object), _apsSnapshotRepository.Object),
            _uploaderSnapshotRepository.Object,
            _stateSpanService.Object,
            _alertRepository.Object,
            DoNotDisturbNows.Over(_alertSettings.Object, _dndWindows.Object),
            _targetRanges.Object,
            new Mock<Nocturne.Core.Contracts.Profiles.Resolvers.IProfileActivationResolver>().Object,
            new Mock<Nocturne.Core.Contracts.Profiles.Resolvers.ITherapySettingsResolver>().Object,
            new Mock<Nocturne.Core.Contracts.Sleep.ISleepService>().Object,
            new Mock<Nocturne.Core.Contracts.Repositories.ITrackerRepository>().Object,
            _reservoirEstimation.Object,
            _sensorStates.Object,
            Mock.Of<Nocturne.Core.Contracts.Glucose.ICanonicalGlucoseService>(),
            Nocturne.API.Tests.TestDoubles.InsulinDeliveryReaders.Over(stateSpans: _suspensionStore.Object),
            Mock.Of<Nocturne.Core.Contracts.Health.IFluidIntakeService>(),

            Options.Create(new AlertEvaluationOptions()));
        _enricher = new SensorContextEnricher(
            enricherDeps,
            new ServiceCollection().BuildServiceProvider(),
            TimeProvider.System,
            NullLogger<SensorContextEnricher>.Instance);

        _sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object,
            _dndWindows.Object,
            _glucoseRepository.Object,
            _enricher,
            _tenantAccessor,
            Options.Create(new AlertEvaluationOptions()),
            new RustAlertReplayEngine(new AlertEngineErrors(
                new Nocturne.API.Tests.Services.BackgroundServices.TestMeterFactory(), TimeProvider.System)),
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()),
            Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(),
            TimeProvider.System);
    }

    private static AlertRuleSnapshot ThresholdRule(Guid id, string @operator, decimal value,
        AlertRuleSeverity severity = AlertRuleSeverity.Warning) =>
        new(id, Guid.NewGuid(), $"{@operator}{value}", AlertConditionType.Threshold,
            $$"""{"schema_version":2,"operator":"{{@operator}}","value":{{value}}}""", severity, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);

    private static SensorGlucose Reading(DateTime at, double mgdl) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = at,
        CreatedAt = at,
        Mgdl = mgdl,
    };

    private sealed class CapturingReplayEngine : IAlertReplayEngine
    {
        public AlertReplayInput? Input { get; private set; }

        public Task<AlertReplayRun> ReplayAsync(AlertReplayInput input, CancellationToken ct)
        {
            Input = input;
            return Task.FromResult(new AlertReplayRun([], [], [], null, []));
        }
    }

    private void SetupReadings(params SensorGlucose[] readings) =>
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

    /// <summary>The readings the repository finds dated before their stream's first arrival.</summary>
    /// <summary>
    /// Places <paramref name="readings"/> in a connection whose first arrival is after all of them, so
    /// they are imported history; every other reading belongs to no stream the repository reports.
    /// </summary>
    private void SetupImported(params SensorGlucose[] readings)
    {
        _glucoseRepository.Setup(r => r.GetStreamReadingsAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) => readings
                .Where(r => r.Timestamp >= from && r.Timestamp <= to)
                .Select(r => new GlucoseStreamReading(r.Id, r.Timestamp, null, "import", null))
                .ToList());
        _glucoseRepository.Setup(r => r.GetStreamFirstArrivalsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GlucoseStreamArrival(null, "import", null, readings.Max(r => r.Timestamp).AddTicks(1))]);
    }

    private static SensorGlucose Arriving(DateTime at, double mgdl, TimeSpan delay)
    {
        var reading = Reading(at, mgdl);
        reading.CreatedAt = at + delay;
        return reading;
    }

    private static AlertRuleSnapshot SignalLoss(Guid id, int minutes) =>
        new(id, Guid.NewGuid(), "signal-loss", AlertConditionType.SignalLoss,
            $$"""{"schema_version":2,"timeout_minutes":{{minutes}}}""", AlertRuleSeverity.Warning, "{}", 0, false, null);

    [NativeFact]
    public async Task A_fire_says_what_met_the_rule_and_one_met_by_a_number_says_nothing()
    {
        var at = new DateTime(2026, 4, 28, 6, 0, 0, DateTimeKind.Utc);
        var target = ThresholdRule(Guid.NewGuid(), "<", 0m) with
        {
            ConditionParams = """{"schema_version":2,"operator":"<","value_from":{"fact":"target_low","offset":5}}""",
        };
        var number = ThresholdRule(Guid.NewGuid(), "<", 80m);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([target, number]);
        _targetRanges.Setup(r => r.FindBGTargetEntryAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetRangeEntry { Low = 70, High = 180 });
        SetupReadings(Reading(at.AddMinutes(1), 72));

        var result = await _sut.ReplayAsync(null, null, at, at.AddMinutes(5), [], CancellationToken.None);

        result.Events.Single(e => e.RuleId == target.Id).MetBy.Should().Equal(
            new AlertMetPoint(0, AlertConditionType.Threshold, null, null, 72m, 75m, AlertLimitFact.TargetLow, 5m));
        result.Events.Single(e => e.RuleId == number.Id).MetBy.Should().BeNull();
    }

    /// <summary>
    /// The target range moves from 70 to 80 at 07:00 between two readings of 78, and a rule over it fires
    /// there, as the live sweep evaluates it, not at the reading after; a rule over a number does not.
    /// </summary>
    [NativeFact]
    public async Task A_rule_over_the_target_range_is_evaluated_where_the_range_moves()
    {
        var windowStart = new DateTime(2026, 4, 28, 6, 50, 0, DateTimeKind.Utc);
        var boundary = new DateTime(2026, 4, 28, 7, 0, 0, DateTimeKind.Utc);
        var target = ThresholdRule(Guid.NewGuid(), "<", 0m) with
        {
            ConditionParams = """{"schema_version":2,"operator":"<","value_from":{"fact":"target_low"}}""",
        };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([target]);
        _targetRanges.Setup(r => r.FindBGTargetEntryAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((long at, string? _, CancellationToken _) =>
                new TargetRangeEntry { Low = at < boundary.ToMills() ? 70 : 80, High = 180 });
        _targetRanges.Setup(r => r.BGTargetHoldsUntilAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime at, CancellationToken _) => at < boundary ? boundary : at.AddDays(1));
        SetupReadings(Reading(windowStart.AddMinutes(8), 78), Reading(windowStart.AddMinutes(12.5), 78));

        var result = await _sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(20), [], CancellationToken.None);

        result.Events.Should().ContainSingle().Which.At.Should().Be(boundary);
        _targetRanges.Verify(
            r => r.BGTargetHoldsUntilAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Exactly(2),
            "a tick before the range can move keeps the instant it has");
    }

    /// <summary>
    /// A rule over the target range names the next boundary, three hours on. The gap between readings is
    /// still sampled every five minutes, so a reservoir that runs low at 06:22 alerts at 06:25.
    /// </summary>
    [NativeFact]
    public async Task A_boundary_hours_ahead_does_not_stop_the_sampling_of_a_gap()
    {
        var windowStart = new DateTime(2026, 4, 28, 6, 0, 0, DateTimeKind.Utc);
        var target = ThresholdRule(Guid.NewGuid(), "<", 0m) with
        {
            ConditionParams = """{"schema_version":2,"operator":"<","value_from":{"fact":"target_low"}}""",
        };
        var reservoir = new AlertRuleSnapshot(
            Guid.NewGuid(), Guid.NewGuid(), "reservoir-low", AlertConditionType.Reservoir,
            """{"schema_version":2,"operator":"<","value":10}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([target, reservoir]);
        _targetRanges.Setup(r => r.FindBGTargetEntryAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetRangeEntry { Low = 70, High = 180 });
        _targetRanges.Setup(r => r.BGTargetHoldsUntilAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(windowStart.AddHours(3));
        _reservoirEstimation.Setup(s => s.GetEstimateAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? at, CancellationToken _) => new Nocturne.API.Services.Devices.ReservoirEstimate(
                at < windowStart.AddMinutes(22) ? 12m : 9m, IsLowerBound: false, IsEstimated: false, IsUpperBound: false, Floor: null));
        SetupReadings(Reading(windowStart, 100));

        var result = await _sut.ReplayAsync(null, null, windowStart, windowStart.AddHours(2), [], CancellationToken.None);

        result.Events.Should().ContainSingle().Which.Should().Match<AlertReplayEvent>(
            e => e.RuleId == reservoir.Id && e.At == windowStart.AddMinutes(25));
    }

    /// <summary>
    /// The newest reading has no value where the target range moves at 07:00, so no bucket is placed and
    /// the next boundary is not read there. The replay goes on to the low at 07:08.
    /// </summary>
    /// <remarks>
    /// The token ends a replay that stays at the boundary, which xUnit's own timeout would leave running.
    /// </remarks>
    [NativeFact]
    public async Task A_boundary_behind_a_reading_with_no_value_does_not_stop_the_replay()
    {
        using var spinGuard = new CancellationTokenSource(Eventually.DefaultPatience);
        var windowStart = new DateTime(2026, 4, 28, 6, 50, 0, DateTimeKind.Utc);
        var boundary = windowStart.AddMinutes(10);
        var low = new AlertRuleSnapshot(
            Guid.NewGuid(), Guid.NewGuid(), "low-bucket", AlertConditionType.GlucoseBucket,
            """{"schema_version":2,"buckets":["low"]}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([low]);
        _targetRanges.Setup(r => r.FindBGTargetEntryAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetRangeEntry { Low = 70, High = 180 });
        _targetRanges.Setup(r => r.BGTargetHoldsUntilAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime at, CancellationToken _) => at < boundary ? boundary : at.AddDays(1));
        SetupReadings(
            Reading(windowStart, 100), Reading(windowStart.AddMinutes(8), 0), Reading(windowStart.AddMinutes(18), 60));

        var result = await _sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(20), [], spinGuard.Token);

        result.Events.Should().ContainSingle().Which.At.Should().Be(windowStart.AddMinutes(18));
    }

    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_auto_resolve_that_reads_a_deleted_rule_resolves_nothing_in_a_replay(bool deleted)
    {
        var other = Guid.NewGuid();
        var windowStart = new DateTime(2026, 4, 28, 6, 50, 0, DateTimeKind.Utc);
        var rule = ThresholdRule(Guid.NewGuid(), "<", 70m) with
        {
            AutoResolveEnabled = true,
            AutoResolveParams = AlertStateTrees.NotFiring(other),
        };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([rule]);
        _alertRepository
            .Setup(r => r.GetDeletedRuleIdsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == other), It.IsAny<CancellationToken>()))
            .ReturnsAsync(deleted ? new HashSet<Guid> { other } : new HashSet<Guid>());
        SetupReadings(Reading(windowStart.AddMinutes(5), 60));

        var result = await _sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(10), [], CancellationToken.None);

        result.Events.Any(e => e.Kind == AlertReplayEventKind.AutoResolved).Should().Be(!deleted);
        result.Events.Should().Contain(e => e.Kind == AlertReplayEventKind.Fired);
    }

    /// <summary>
    /// Every rule is evaluated at the window's start and at each reading where live evaluated it:
    /// its arrival, however late, unless it is imported history, then its timestamp. A gap longer
    /// than five minutes samples the other facts every five minutes from the last tick, and the
    /// engine steps on to the window's end (docs/alerts/engine-semantics.md §8). A reading uploaded
    /// late is evaluated after one uploaded on time, and its context keeps the newer reading.
    /// </summary>
    [NativeFact]
    public async Task Ticks_are_the_readings_where_live_evaluated_them_and_samples_of_the_gaps()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var windowEnd = windowStart.AddMinutes(40);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        var import = Arriving(windowStart.AddMinutes(30), 130, TimeSpan.FromDays(1));
        var afterSilence = Reading(windowStart.AddMinutes(2.5), 100);
        StoredAfterSilence.Mark(afterSilence);
        SetupReadings(
            afterSilence,
            Arriving(windowStart.AddMinutes(19), 110, TimeSpan.FromMinutes(6)),
            Arriving(windowStart.AddMinutes(23), 120, TimeSpan.FromSeconds(30)),
            import);
        SetupImported(import);
        var engine = new CapturingReplayEngine();
        var sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object, _dndWindows.Object, _glucoseRepository.Object, _enricher,
            _tenantAccessor, Options.Create(new AlertEvaluationOptions()), engine,
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()), Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(), TimeProvider.System);

        await sut.ReplayAsync(null, null, windowStart, windowEnd, [], CancellationToken.None);

        engine.Input!.Until.Should().Be(windowEnd);
        engine.Input.Ticks.Select(t => ((t.At - windowStart).TotalMinutes, t.Reading, t.Context.LatestValue))
            .Should().Equal(new (double, bool, decimal?)[]
            {
                (0, true, null), (2.5, true, null), (7.5, false, null), (12.5, false, null),
                (17.5, false, null), (22.5, false, null), (23.5, true, 120m), (25, true, 120m),
                (30, true, 130m), (35, false, 130m),
            });
        var imported = engine.Input.Ticks.Single(t => t.At == windowStart.AddMinutes(30)).Context;
        imported.LatestReceivedAt.Should().BeNull("imported history was not received by live as it came");
        engine.Input.Ticks.Single(t => t.At == windowStart.AddMinutes(2.5)).Context.LastReadingAt
            .Should().Be(windowStart.AddMinutes(2.5), "it is still the last signal");
        engine.Input.Ticks.Single(t => t.At == windowStart.AddMinutes(2.5)).Context.LatestSource.Should().NotBeNull();
        engine.Input.Ticks.Single(t => t.At == windowStart.AddMinutes(23.5)).Context.LatestReceivedAt
            .Should().Be(windowStart.AddMinutes(23.5));
    }

    /// <summary>
    /// Each tick carries the recent readings of its newest reading, selected as live selects them
    /// from the readings replay walks: its stream and uploader with a value, back 180 minutes from it,
    /// those before the window included, and only those that had arrived by the tick
    /// (docs/alerts/engine-semantics.md §4, recent readings).
    /// </summary>
    [NativeFact]
    public async Task Each_tick_carries_the_recent_readings_that_had_arrived_by_it()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new AlertRuleSnapshot(Guid.NewGuid(), Guid.NewGuid(), "fall", AlertConditionType.GlucoseChange,
                    """{"schema_version":2,"operator":"<=","value":-30,"window_minutes":15}""", AlertRuleSeverity.Warning, "{}", 0,
                    AutoResolveEnabled: false, AutoResolveParams: null),
            });
        var otherUploader = Reading(windowStart.AddMinutes(3), 300);
        otherUploader.DataSource = "xdrip";
        SetupReadings(
            Reading(windowStart.AddMinutes(-171), 155),
            Reading(windowStart.AddMinutes(-170), 150),
            Reading(windowStart.AddMinutes(2), 0),
            otherUploader,
            Reading(windowStart.AddMinutes(5), 120),
            Arriving(windowStart.AddMinutes(8), 115, TimeSpan.FromMinutes(12)),
            Reading(windowStart.AddMinutes(10), 100));
        var engine = new CapturingReplayEngine();
        var sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object, _dndWindows.Object, _glucoseRepository.Object, _enricher,
            _tenantAccessor, Options.Create(new AlertEvaluationOptions()), engine,
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()), Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(), TimeProvider.System);

        await sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(25), [], CancellationToken.None);

        IEnumerable<(double, decimal)> SeriesAt(double minutes) => engine.Input!.Ticks
            .Single(t => t.At == windowStart.AddMinutes(minutes)).Context.GlucoseSeries
            .Select(p => ((p.At - windowStart).TotalMinutes, p.Mgdl));
        SeriesAt(5).Should().Equal((-171d, 155m), (-170d, 150m), (5d, 120m));
        SeriesAt(10).Should().Equal((-170d, 150m), (5d, 120m), (10d, 100m));
        SeriesAt(20).Should().Equal((-170d, 150m), (5d, 120m), (8d, 115m), (10d, 100m));
        _glucoseRepository.Verify(r => r.GetAsync(
            windowStart.AddMinutes(-180), windowStart.AddMinutes(25), null, null, It.IsAny<int>(), It.IsAny<int>(), false,
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical));
    }

    private static SensorGlucose From(string dataSource, SensorGlucose reading)
    {
        reading.DataSource = dataSource;
        return reading;
    }

    /// <summary>
    /// Two apps upload one CGM and the primary of each duplicate group is whichever copy came first,
    /// so it alternates between them. An uploader's recent readings hold its own copies the canonical
    /// read hides, a 65 behind the other app's 66 among them, and a reading of a bucket its stream
    /// lost to another stream, but not a copy in its newest reading's own duplicate group, nor a
    /// hidden copy before it arrived. A reading it sent twice is one point, its group's primary
    /// (docs/alerts/engine-semantics.md §4, recent readings).
    /// </summary>
    [NativeFact]
    public async Task A_ticks_recent_readings_hold_the_uploaders_own_hidden_copies()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new AlertRuleSnapshot(Guid.NewGuid(), Guid.NewGuid(), "lowest", AlertConditionType.GlucoseExtreme,
                    """{"schema_version":2,"of":"min","operator":"<","value":70,"window_minutes":30}""", AlertRuleSeverity.Warning, "{}", 0,
                    AutoResolveEnabled: false, AutoResolveParams: null),
            });
        const string Dexcom = "dexcom-connector";
        const string Xdrip = "xdrip";
        var d0 = From(Dexcom, Reading(windowStart, 66));
        var x5 = From(Xdrip, Reading(windowStart.AddMinutes(5), 90));
        var d10 = From(Dexcom, Reading(windowStart.AddMinutes(10), 95));
        var x15 = From(Xdrip, Reading(windowStart.AddMinutes(15), 100));
        SetupReadings(d0, x5, d10, x15);
        _glucoseRepository
            .Setup(r => r.GetHiddenAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new (SensorGlucose, Guid?)[]
            {
                (From(Xdrip, Reading(windowStart.AddMinutes(-30), 120)), null),
                (From(Xdrip, Reading(windowStart, 65)), d0.Id),
                (From(Dexcom, Reading(windowStart.AddMinutes(5), 90)), x5.Id),
                (From(Xdrip, Reading(windowStart.AddMinutes(5).AddSeconds(5), 91)), x5.Id),
                (From(Xdrip, Reading(windowStart.AddMinutes(10), 95)), d10.Id),
                (From(Xdrip, Arriving(windowStart.AddMinutes(12), 97, TimeSpan.FromMinutes(18))), null),
                (From(Xdrip, Reading(windowStart.AddMinutes(15), 101)), x15.Id),
            });
        var engine = new CapturingReplayEngine();
        var sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object, _dndWindows.Object, _glucoseRepository.Object, _enricher,
            _tenantAccessor, Options.Create(new AlertEvaluationOptions()), engine,
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()), Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(), TimeProvider.System);

        await sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(35), [], CancellationToken.None);

        IEnumerable<(double, decimal)> SeriesAt(double minutes) => engine.Input!.Ticks
            .Single(t => t.At == windowStart.AddMinutes(minutes)).Context.GlucoseSeries
            .Select(p => ((p.At - windowStart).TotalMinutes, p.Mgdl));
        SeriesAt(15).Should().Equal((-30d, 120m), (0d, 65m), (5d, 90m), (10d, 95m), (15d, 100m));
        SeriesAt(30).Should().Equal((-30d, 120m), (0d, 65m), (5d, 90m), (10d, 95m), (12d, 97m), (15d, 100m));
        _glucoseRepository.Verify(r => r.GetHiddenAsync(
            windowStart.AddMinutes(-180), windowStart.AddMinutes(35), It.IsAny<int>(),
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()));
    }

    /// <summary>A replay with no rule that reads the recent readings sends none and reads none before the trend's gap.</summary>
    [NativeFact]
    public async Task A_replay_with_no_windowed_rule_carries_no_recent_readings()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        SetupReadings(Reading(windowStart.AddMinutes(-10), 150), Reading(windowStart.AddMinutes(5), 120));
        var engine = new CapturingReplayEngine();
        var sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object, _dndWindows.Object, _glucoseRepository.Object, _enricher,
            _tenantAccessor, Options.Create(new AlertEvaluationOptions()), engine,
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()), Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(), TimeProvider.System);

        await sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(10), [], CancellationToken.None);

        engine.Input!.Ticks.Should().OnlyContain(t => t.Context.GlucoseSeries.Count == 0);
        _glucoseRepository.Verify(r => r.GetAsync(
            windowStart - ReadingTrend.MaxGap, windowStart.AddMinutes(10), null, null, It.IsAny<int>(), It.IsAny<int>(), false,
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical));
    }

    /// <summary>
    /// A reading with no glucose value is replayed as live reads it: no value, the sensor's
    /// no_value state from the first such reading, and signal loss measured from the last reading
    /// with a value (docs/alerts/engine-semantics.md §8).
    /// </summary>
    [NativeFact]
    public async Task A_reading_with_no_value_is_replayed_as_the_no_value_state()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        var noValue = Reading(windowStart.AddMinutes(15), 0);
        noValue.TrendRate = -4;
        SetupReadings(
            Reading(windowStart.AddMinutes(5), 60),
            Reading(windowStart.AddMinutes(10), 0),
            noValue,
            Reading(windowStart.AddMinutes(20), 80));
        var engine = new CapturingReplayEngine();
        var sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object, _dndWindows.Object, _glucoseRepository.Object, _enricher,
            _tenantAccessor, Options.Create(new AlertEvaluationOptions()), engine,
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()), Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(), TimeProvider.System);

        await sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(25), [], CancellationToken.None);

        SensorContext At(double minutes) => engine.Input!.Ticks.Single(t => t.At == windowStart.AddMinutes(minutes)).Context;
        At(5).SensorState.Should().BeNull();
        var valueless = At(15);
        valueless.LatestValue.Should().BeNull("a reading with no value is not a reading of zero");
        (valueless.TrendRate, valueless.TrendBucket).Should().Be(((decimal?)null, (TrendBucket?)null));
        valueless.LatestTimestamp.Should().Be(windowStart.AddMinutes(15));
        valueless.LastReadingAt.Should().Be(windowStart.AddMinutes(5));
        valueless.SensorState.Should().Be(new SensorStateSnapshot(SensorState.NoValue, windowStart.AddMinutes(10)));
        At(20).Should().Match<SensorContext>(c => c.LatestValue == 80m && c.SensorState == null && c.LastReadingAt == windowStart.AddMinutes(20));
    }

    [NativeFact]
    public async Task The_sensors_reports_are_read_once_and_each_tick_carries_the_one_it_knew()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        var readings = Enumerable.Range(0, 6).Select(i => Reading(windowStart.AddMinutes(5 * i), 100)).ToArray();
        foreach (var reading in readings)
            (reading.Device, reading.DataSource) = ("cgm", "connector");
        SetupReadings(readings);
        var reportedAt = windowStart.AddMinutes(10);
        _sensorStates
            .Setup(r => r.GetWindowAsync(
                windowStart - SensorStateReports.MaxAge, windowStart.AddMinutes(30), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ArrivedSensorStateReport(
                new SensorStateReport { Device = "cgm", DataSource = "connector", Timestamp = reportedAt, CreatedAt = reportedAt, State = SensorState.Error },
                reportedAt)]);
        var engine = new CapturingReplayEngine();
        var sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object, _dndWindows.Object, _glucoseRepository.Object, _enricher,
            _tenantAccessor, Options.Create(new AlertEvaluationOptions()), engine,
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()), Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(), TimeProvider.System);

        await sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(30), [], CancellationToken.None);

        engine.Input!.Ticks.Should().HaveCount(6);
        engine.Input.Ticks.Where(t => t.Context.SensorState is { State: SensorState.Error }).Select(t => t.At)
            .Should().Equal(engine.Input.Ticks.Select(t => t.At)
                .Where(at => at >= reportedAt && at <= reportedAt + SensorStateReports.MaxAge));
        _sensorStates.Verify(r => r.GetWindowAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _sensorStates.VerifyNoOtherCalls();
    }

    /// <summary>
    /// A reading uploaded late reaches live after its timestamp, so the outage live measures runs
    /// until the arrival. Readings at 00:00 and 00:17, each four minutes late: a 20-minute signal
    /// loss fires at 00:20, before the second arrives.
    /// </summary>
    [NativeFact]
    public async Task Signal_loss_fires_over_an_upload_delay_as_live_does()
    {
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { SignalLoss(Guid.NewGuid(), 20) });
        var delay = TimeSpan.FromMinutes(4);
        SetupReadings(Arriving(dayStart.AddHours(1), 100, delay), Arriving(dayStart.AddHours(1).AddMinutes(17), 100, delay));

        var result = await _sut.ReplayAsync(null, null, dayStart.AddHours(1), dayStart.AddHours(2), [], CancellationToken.None);

        result.Events.Where(e => e.Kind == AlertReplayEventKind.Fired).Select(e => e.At)
            .Should().Equal(dayStart.AddHours(1).AddMinutes(20), dayStart.AddHours(1).AddMinutes(37));
    }

    /// <summary>
    /// A connector that catches up after an outage uploads the readings it missed at once, up to
    /// 17 minutes late. Live saw the outage until the catch-up, so a 20-minute signal loss fires at
    /// 00:50 and ends at the catch-up at 00:52.
    /// </summary>
    [NativeFact]
    public async Task A_catch_up_after_an_outage_shows_the_signal_loss_live_raised()
    {
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { SignalLoss(Guid.NewGuid(), 20) });
        var catchUp = dayStart.AddMinutes(52);
        SetupReadings(Enumerable.Range(0, 11)
            .Select(i => dayStart.AddMinutes(5 * i))
            .Select(at => at <= dayStart.AddMinutes(30) ? Reading(at, 100) : Arriving(at, 100, catchUp - at))
            .ToArray());

        var result = await _sut.ReplayAsync(null, null, dayStart, dayStart.AddHours(1), [], CancellationToken.None);

        result.Events.Where(e => e.Kind == AlertReplayEventKind.Fired).Select(e => e.At)
            .Should().Equal(dayStart.AddMinutes(50));
    }

    /// <summary>
    /// A first connect brings in the days before it: readings dated before the stream first sent
    /// anything are imported history, replayed at their timestamps, so the gap inside them reads as
    /// it would have live and the time before the connect is not one long outage. Readings every
    /// 5 minutes from 00:00 to 01:55 with none from 00:30 to 01:05, all stored at the connect at
    /// 02:00, then live readings: a 30-minute signal loss fires once, at 00:55, in the gap.
    /// </summary>
    [NativeFact]
    public async Task A_first_connect_backfill_reads_its_gaps_from_its_timestamps()
    {
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { SignalLoss(Guid.NewGuid(), 30) });
        var connect = dayStart.AddHours(2);
        var backfill = Enumerable.Range(0, 24)
            .Select(i => dayStart.AddMinutes(5 * i))
            .Where(at => at < dayStart.AddMinutes(30) || at > dayStart.AddMinutes(65))
            .Select(at => Arriving(at, 100, connect - at))
            .ToArray();
        SetupReadings([.. backfill, Arriving(connect.AddMinutes(5), 100, TimeSpan.FromSeconds(20)),
            Arriving(connect.AddMinutes(10), 100, TimeSpan.FromSeconds(20))]);
        SetupImported(backfill);

        var result = await _sut.ReplayAsync(null, null, dayStart, dayStart.AddHours(3), [], CancellationToken.None);

        result.Events.Where(e => e.Kind == AlertReplayEventKind.Fired).Select(e => e.At)
            .Should().Equal(dayStart.AddMinutes(55), dayStart.AddMinutes(160));
    }

    [NativeFact]
    public async Task An_imported_reading_in_a_windows_first_minutes_is_replayed_at_its_timestamp()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        var low = Arriving(windowStart.AddMinutes(10), 60, TimeSpan.FromDays(1));
        SetupReadings(low);
        SetupImported(low);

        var result = await _sut.ReplayAsync(null, null, windowStart, windowStart.AddHours(1), [], CancellationToken.None);

        result.Events.Where(e => e.Kind == AlertReplayEventKind.Fired).Select(e => e.At).Should().Equal(low.Timestamp);
    }

    [NativeFact]
    public async Task A_reading_stored_just_before_its_own_time_is_replayed_at_its_timestamp()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        var low = Arriving(windowStart.AddMinutes(10), 60, TimeSpan.FromMinutes(-1));
        SetupReadings(low);

        var result = await _sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(20), [], CancellationToken.None);

        result.Events.Should().ContainSingle().Which.At.Should().Be(low.Timestamp);
    }

    [NativeFact]
    public async Task A_window_given_end_first_is_replayed_from_its_earlier_instant()
    {
        var earlier = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var later = earlier.AddHours(2);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        SetupReadings(Reading(earlier.AddHours(1), 60));

        var result = await _sut.ReplayAsync(null, null, later, earlier, [], CancellationToken.None);

        result.WindowStart.Should().Be(earlier);
        result.WindowEnd.Should().Be(later);
        result.Events.Should().ContainSingle().Which.At.Should().Be(earlier.AddHours(1));
    }

    /// <summary>
    /// A backfilled day (dated before its stream first sent anything) is aged from each reading's
    /// timestamp, so the hour-long gap in it reads stale as it would have live. Readings at 00:00,
    /// 00:05, 01:05 and 01:10 against a below-70 rule with the 12-minute bound: under <c>met</c>
    /// the stale gap fires; under <c>not_met</c> it ends the excursion, and the low after it fires
    /// again; under <c>hold</c> the excursion is held across the gap. Under <c>met</c> the last
    /// reading goes stale again 12 minutes after it.
    /// </summary>
    [NativeTheory]
    [InlineData("met", 100, 100, "17+ 82+")]
    [InlineData("not_met", 60, 60, "0 65")]
    [InlineData("hold", 60, 60, "0")]
    public async Task A_backfilled_day_goes_stale_across_its_gaps(
        string onUnknown, double before, double after, string fires)
    {
        var ruleId = Guid.NewGuid();
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(ruleId, "<", 70m) with { OnUnknown = onUnknown } });
        var backfill = TimeSpan.FromDays(1);
        SensorGlucose[] readings =
        [
            Arriving(dayStart, before, backfill),
            Arriving(dayStart.AddMinutes(5), before, backfill),
            Arriving(dayStart.AddMinutes(65), after, backfill),
            Arriving(dayStart.AddMinutes(70), 100, backfill),
        ];
        SetupReadings(readings);
        SetupImported(readings);

        var result = await _sut.ReplayAsync(null, null, dayStart, dayStart.AddHours(2), [], CancellationToken.None);

        // "17+" is the first instant past minute 17, where a stale reading turns unknown.
        var expected = fires.Split(' ').Select(f => f.EndsWith('+')
            ? dayStart.AddMinutes(int.Parse(f.TrimEnd('+'), CultureInfo.InvariantCulture)).AddTicks(1)
            : dayStart.AddMinutes(int.Parse(f, CultureInfo.InvariantCulture)));
        result.Events.Where(e => e.Kind == AlertReplayEventKind.Fired).Select(e => e.At).Should().Equal(expected);
    }

    [NativeFact]
    public async Task EmptyTenantId_ReturnsEmpty()
    {
        var sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object, _dndWindows.Object, _glucoseRepository.Object, _enricher,
            new SettableTenantAccessor(), Options.Create(new AlertEvaluationOptions()),
            new RustAlertReplayEngine(new AlertEngineErrors(
                new Nocturne.API.Tests.Services.BackgroundServices.TestMeterFactory(), TimeProvider.System)),
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()),
            Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(),
            TimeProvider.System);

        var result = await sut.ReplayAsync(null, null, null, null, [], CancellationToken.None);

        result.Events.Should().BeEmpty();
    }

    [NativeFact]
    public async Task NoRules_ReturnsEmptyEventsButValidWindow()
    {
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AlertRuleSnapshot>());

        var result = await _sut.ReplayAsync(
            new DateOnly(2026, 4, 28), "UTC", null, null, [], CancellationToken.None);

        result.Events.Should().BeEmpty();
        result.WindowStart.Should().Be(new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc));
        result.WindowEnd.Should().Be(new DateTime(2026, 4, 29, 0, 0, 0, DateTimeKind.Utc));
    }

    [NativeFact]
    public async Task ThresholdBelow_LowReading_FiresOneEventAtLeadingEdge()
    {
        var ruleId = Guid.NewGuid();
        var rule = ThresholdRule(ruleId, "<", 70m);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });

        // Single low reading at 04:00, then a clear at 04:30, then another low at 05:00.
        var readings = new[]
        {
            Reading(dayStart.AddHours(4), 65),
            Reading(dayStart.AddHours(4).AddMinutes(30), 95),
            Reading(dayStart.AddHours(5), 60),
        };
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.Events.Should().OnlyContain(e => e.RuleId == ruleId);
        result.Events.Where(e => e.Kind == AlertReplayEventKind.Fired).Select(e => e.At)
            .Should().Equal(dayStart.AddHours(4), dayStart.AddHours(5));
    }

    [NativeFact]
    public async Task ContinuouslyMet_ProducesSingleLeadingEdgeEvent()
    {
        var rule = ThresholdRule(Guid.NewGuid(), "<", 70m);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });

        // Continuous low for an hour — should produce ONE event at the first low tick.
        var readings = Enumerable.Range(0, 12)
            .Select(i => Reading(dayStart.AddHours(2).AddMinutes(i * 5), 60))
            .ToArray();
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.Events.Should().HaveCount(1);
        result.Events[0].At.Should().Be(dayStart.AddHours(2));
    }

    [NativeFact]
    public async Task ScopedDnd_LowsWindow_SuppressesALowRuleInReplay()
    {
        var rule = new AlertRuleSnapshot(Guid.NewGuid(), _tenantId, "low", AlertConditionType.Threshold,
            """{"schema_version":2,"operator":"<","value":70}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null, AllowThroughDnd: false,
            ScopeClass: RuleScopeClass.Low);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });

        // A lows window received before the fire tick (created_at <= tick) and active across it.
        _dndWindows.Setup(r => r.GetReceivedByAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new DndWindowSnapshot(DndScope.Lows, StartedAt: dayStart, EndsAt: null, ClearedAt: null, CreatedAt: dayStart),
            });

        var readings = Enumerable.Range(0, 12)
            .Select(i => Reading(dayStart.AddHours(2).AddMinutes(i * 5), 60))
            .ToArray();
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.Events.Should().HaveCount(1);
        result.Events[0].Kind.Should().Be(AlertReplayEventKind.SuppressedByDnd);
    }

    /// <summary>
    /// The rule under edit takes its class from the condition it carries: an edit that turns a low rule
    /// into a high one, or the other way, is muted by the window of its new side alone.
    /// </summary>
    [NativeTheory]
    [InlineData(false, "<", 60, DndScope.Lows, true)]
    [InlineData(false, "<", 60, DndScope.Highs, false)]
    [InlineData(false, ">", 200, DndScope.Highs, true)]
    [InlineData(true, "<", 60, DndScope.Lows, true)]
    [InlineData(true, ">", 200, DndScope.Highs, true)]
    [InlineData(true, ">", 200, DndScope.Lows, false)]
    public async Task ScopedDnd_mutes_the_rule_under_edit_by_its_own_condition(
        bool saved, string @operator, double mgdl, DndScope scope, bool muted)
    {
        SetupReadingsByWindow(Reading(SearchNow.AddHours(-2), mgdl));
        _dndWindows.Setup(r => r.GetReceivedByAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DndWindowSnapshot(
                scope, StartedAt: SearchNow.AddDays(-2), EndsAt: null, ClearedAt: null, CreatedAt: SearchNow.AddDays(-2))]);
        var draft = LowDraft() with
        {
            ConditionParams = $$"""{"schema_version":2,"operator":"{{@operator}}","value":{{(@operator == "<" ? 70 : 180)}}}""",
        };
        var stored = ThresholdRule(Guid.NewGuid(), "<", 65m) with { ScopeClass = RuleScopeClass.Low };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(saved ? [stored] : []);
        _alertRepository.Setup(r => r.GetRuleAsync(stored.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertRuleRecord(stored, null, true, null, null, []));
        if (saved)
            draft = draft with { Id = stored.Id };
        var expected = muted ? AlertReplayEventKind.SuppressedByDnd : AlertReplayEventKind.Fired;

        var replay = await FiringSearch().ReplayDryRunAsync(
            null, null, SearchNow.AddHours(-6), SearchNow, draft, [], CancellationToken.None);
        var search = await FiringSearch().FindFiringsAsync(draft, lastDayOnly: true, CancellationToken.None);

        replay.Events.Select(e => e.Kind).Should().Equal(expected);
        search.Firings.Select(f => f.Kind).Should().Equal(expected);
    }

    [NativeFact]
    public async Task ScopedDnd_WindowReceivedAfterTheFire_DoesNotSuppress_ReceiptGating()
    {
        var rule = new AlertRuleSnapshot(Guid.NewGuid(), _tenantId, "low", AlertConditionType.Threshold,
            """{"schema_version":2,"operator":"<","value":70}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null, AllowThroughDnd: false,
            ScopeClass: RuleScopeClass.Low);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });

        // The window's intent (StartedAt) covers the fire, but it was *received* an hour after
        // the fire tick — receipt gating (created_at <= tick) must NOT retroactively suppress.
        _dndWindows.Setup(r => r.GetReceivedByAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new DndWindowSnapshot(DndScope.Lows, StartedAt: dayStart, EndsAt: null, ClearedAt: null,
                    CreatedAt: dayStart.AddHours(3)),
            });

        var readings = Enumerable.Range(0, 12)
            .Select(i => Reading(dayStart.AddHours(2).AddMinutes(i * 5), 60))
            .ToArray();
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.Events.Should().HaveCount(1);
        result.Events[0].Kind.Should().Be(AlertReplayEventKind.Fired);
    }

    [NativeFact]
    public async Task DoNotDisturbLeaf_EvaluatesTrueAtTicksWhereAnAllWindowWasActive()
    {
        // A do_not_disturb(is_active=true) rule with AllowThroughDnd so the fire is not
        // itself suppressed by the same all-window that makes the leaf true.
        var ruleId = Guid.NewGuid();
        var rule = new AlertRuleSnapshot(ruleId, _tenantId, "dnd-on", AlertConditionType.DoNotDisturb,
            """{"schema_version":2,"is_active":true}""", AlertRuleSeverity.Info, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null, AllowThroughDnd: true);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });

        // A scope=all window active (and received) 02:00-03:00; replay must reconstruct
        // ActiveDoNotDisturb from it so the leaf evaluates true across exactly that span.
        _dndWindows.Setup(r => r.GetReceivedByAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new DndWindowSnapshot(DndScope.All, StartedAt: dayStart.AddHours(2),
                    EndsAt: dayStart.AddHours(3), ClearedAt: null, CreatedAt: dayStart.AddHours(2)),
            });

        // The leaf needs no glucose; replay still walks the day on no-data ticks.
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        // One leading-edge fire at the window start; the leaf goes false again at expiry.
        result.Events.Should().OnlyContain(e => e.RuleId == ruleId);
        result.Events.Select(e => e.Kind).Should().Equal(AlertReplayEventKind.Fired, AlertReplayEventKind.Closed);
        result.Events[0].At.Should().Be(dayStart.AddHours(2));
        result.Events[0].EndedAt.Should().BeCloseTo(dayStart.AddHours(3), TimeSpan.FromMilliseconds(1));
    }

    [NativeFact]
    public async Task MultipleRules_OrderedByTopologicalDependency()
    {
        // Rule A: threshold < 70
        // Rule B: alert_state(A, "firing") — should fire at the SAME tick as A, but only after.
        var ruleAId = Guid.NewGuid();
        var ruleBId = Guid.NewGuid();
        var ruleA = ThresholdRule(ruleAId, "<", 70m);
        var ruleB = new AlertRuleSnapshot(ruleBId, _tenantId, "B-chains-A",
            AlertConditionType.AlertState,
            $$"""{"schema_version":2,"alert_id":"{{ruleAId}}","state":"firing"}""",
            AlertRuleSeverity.Critical, "{}", 0, false, null);

        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        // Insertion order is B then A (deliberately reversed) — topo-sort must put A first
        // so B sees A's "firing" snapshot in the same tick.
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ruleB, ruleA });

        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { Reading(dayStart.AddHours(3), 60) });

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        // Both should fire. A first (its event was added first within the tick), then B.
        result.Events.Should().HaveCount(2);
        result.Events[0].RuleId.Should().Be(ruleAId);
        result.Events[1].RuleId.Should().Be(ruleBId);
    }

    [NativeFact]
    public async Task SameTickOpenAndAutoResolve_EmitsFiredThenAutoResolved()
    {
        // Mirror of AlertOrchestrator.EvaluateRuleAsync: HandleExcursionOpened runs first,
        // then TryAutoResolveAsync runs unconditionally on the same reading. A rule whose
        // body opens at tick T and whose auto-resolve predicate is already true at T should
        // produce both events at T (live stamps resolution_reason="auto_resolve" on the
        // near-zero-duration excursion). Replay must mirror this — gating auto-resolve on
        // the previous tick's wasFiring would silently drop the resolve.
        var ruleId = Guid.NewGuid();
        // Open condition: glucose < 80. Auto-resolve: glucose > 70. A reading at 75 satisfies
        // both simultaneously.
        var rule = new AlertRuleSnapshot(
            ruleId, _tenantId, "open-and-resolve",
            AlertConditionType.Threshold,
            """{"schema_version":2,"operator":"<","value":80}""",
            AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: true,
            AutoResolveParams: """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":70}}""");

        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });
        // First reading at 03:00 satisfies both predicates (open + immediate resolve);
        // second reading at 03:05 is well above both so subsequent ticks stay quiet and the
        // assertion locks the same-tick pair in isolation.
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[]
            {
                Reading(dayStart.AddHours(3), 75),
                Reading(dayStart.AddHours(3).AddMinutes(5), 110),
            });

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.Events.Should().HaveCount(2);
        result.Events[0].RuleId.Should().Be(ruleId);
        result.Events[0].Kind.Should().Be(AlertReplayEventKind.Fired);
        result.Events[1].RuleId.Should().Be(ruleId);
        result.Events[1].Kind.Should().Be(AlertReplayEventKind.AutoResolved);
        result.Events[0].At.Should().Be(result.Events[1].At, "fire and auto-resolve happen on the same tick");
        result.Events.Select(e => e.EndedAt).Should().Equal(result.Events[1].At, null);
    }

    /// <summary>Two rules open at once, each with an end of its own, and the second low runs on past the window.</summary>
    [NativeFact]
    public async Task An_alert_ends_where_its_own_rule_closes_and_one_open_at_the_end_has_no_end()
    {
        var start = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var (low, lower) = (ThresholdRule(Guid.NewGuid(), "<", 80), ThresholdRule(Guid.NewGuid(), "<", 60));
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([low, lower]);
        double[] glucose = [100, 70, 55, 70, 100, 100, 70, 70];
        SetupReadingsByWindow([.. glucose.Select((mgdl, i) => Reading(start.AddMinutes(i * 5), mgdl))]);

        var result = await _sut.ReplayAsync(null, null, start, start.AddMinutes(40), [], CancellationToken.None);

        List<AlertReplayEvent> Of(AlertRuleSnapshot rule) => [.. result.Events.Where(e => e.RuleId == rule.Id)];
        Of(low).Select(e => e.Kind).Should().Equal(AlertReplayEventKind.Fired, AlertReplayEventKind.Closed, AlertReplayEventKind.Fired);
        Of(lower).Select(e => e.Kind).Should().Equal(AlertReplayEventKind.Fired, AlertReplayEventKind.Closed);
        Of(low).Select(e => e.EndedAt).Should().Equal(Of(low)[1].At, null, null);
        Of(lower).Select(e => e.EndedAt).Should().Equal(Of(lower)[1].At, null);
        Of(low)[1].At.Should().BeCloseTo(start.AddMinutes(20), TimeSpan.FromMilliseconds(1));
        Of(lower)[1].At.Should().BeCloseTo(start.AddMinutes(15), TimeSpan.FromMilliseconds(1));
    }

    [NativeFact]
    public async Task RollingWindow_When_Date_IsNull()
    {
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AlertRuleSnapshot>());

        var result = await _sut.ReplayAsync(null, null, null, null, [], CancellationToken.None);

        (result.WindowEnd - result.WindowStart).Should().BeCloseTo(TimeSpan.FromHours(24), TimeSpan.FromSeconds(5));
    }

    [NativeFact]
    public async Task LoopStale_fires_the_first_instant_past_its_bound()
    {
        // ApsSnapshot at dayStart+02:00; thereafter loop is silent. A loop_stale > 5 rule
        // fires the first instant more than 5 minutes have elapsed since the last cycle, between
        // the samples, as the live sweep would within its cadence.
        var ruleId = Guid.NewGuid();
        var rule = new AlertRuleSnapshot(ruleId, _tenantId, "loop-stale-5",
            AlertConditionType.LoopStale,
            """{"schema_version":2,"operator":">","minutes":5}""",
            AlertRuleSeverity.Warning, "{}", 0, false, null);

        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var lastCycle = dayStart.AddHours(2);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        // The enricher uses GetLatestTimestampAsync(asOf) — pinned to each replay tick. We
        // emulate "no cycle ever happened before lastCycle, then lastCycle is the only one"
        // by returning lastCycle when asOf >= lastCycle and null otherwise.
        _apsSnapshotRepository.Setup(r => r.GetLatestTimestampAsOfAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? asOf, CancellationToken _) =>
                asOf is not null && asOf.Value >= lastCycle ? lastCycle : null);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.Events.Should().NotBeEmpty();
        result.Events[0].RuleId.Should().Be(ruleId);
        result.Events[0].At.Should().Be(lastCycle.AddMinutes(5).AddTicks(1));
    }

    [NativeFact]
    public async Task PumpSuspended_fires_at_correct_replay_tick()
    {
        // A pump-suspended StateSpan opens at 03:00 with no end. Rule: pump_suspended is_active=true.
        // The freshness gate requires a recent PumpSnapshot — we provide one at every replay
        // tick (Timestamp = asOf - 1 min) so the suspension projection isn't suppressed.
        var ruleId = Guid.NewGuid();
        var rule = new AlertRuleSnapshot(ruleId, _tenantId, "pump-suspended",
            AlertConditionType.PumpSuspended,
            """{"schema_version":2,"is_active":true}""",
            AlertRuleSeverity.Warning, "{}", 0, false, null);

        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var spanStart = dayStart.AddHours(3);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        _pumpSnapshotRepository.Setup(r => r.GetLatestAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? asOf, CancellationToken _) =>
                asOf is null ? null : new PumpSnapshot { Timestamp = asOf.Value.AddMinutes(-1), BatteryPercent = 80 });

        var suspension = new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = spanStart,
        };
        Nocturne.API.Tests.TestDoubles.PumpDeliveryStores.HoldPumpModeLikeTheRepository(_suspensionStore, suspension);
        _stateSpanService.Setup(s => s.GetStateSpansAsync(
                StateSpanCategory.PumpMode, It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpanCategory? _, string? _, DateTime? _, DateTime? to, string? _, bool? _,
                    int _, int _, bool _, CancellationToken _) =>
                to is null || suspension.StartTimestamp <= to ? [suspension] : Array.Empty<StateSpan>());

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.Events.Should().HaveCount(1);
        result.Events[0].RuleId.Should().Be(ruleId);
        // First tick at-or-after spanStart is exactly 03:00 since 5-min ticks land on 0/5/10/...
        result.Events[0].At.Should().Be(spanStart);
    }

    /// <summary>
    /// Replay must emit a <c>latest_glucose</c> fact timeline so the rule sidebar can
    /// annotate threshold leaves with the current value at the playhead. Asserts the
    /// glucose value flows through change-detection (rounded to integer mg/dL) and the
    /// emitted points match the readings.
    /// </summary>
    [NativeFact]
    public async Task FactTimelines_LatestGlucose_EmitsOnReadingChange()
    {
        var rule = ThresholdRule(Guid.NewGuid(), "<", 70m);
        var date = new DateOnly(2026, 4, 28);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });

        // Three distinct values at 04:00/04:30/05:00 — expect ≥ 3 emitted points
        // (the snapshot also seeds a baseline at first observation if non-null).
        var readings = new[]
        {
            Reading(dayStart.AddHours(4), 65),
            Reading(dayStart.AddHours(4).AddMinutes(30), 95),
            Reading(dayStart.AddHours(5), 60),
        };
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.FactTimelines.Should().ContainKey("latest_glucose");
        var glucosePoints = result.FactTimelines["latest_glucose"];
        glucosePoints.Select(p => p.Value).Should().ContainInOrder(65m, 95m, 60m);
    }

    [NativeFact]
    public async Task FactTimelines_SayWhenTheLatestGlucoseIsAStandIn()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        var low = Reading(windowStart.AddMinutes(5), 39);
        low.OutsideSensorRange = SensorRangeSide.Below;
        var high = Reading(windowStart.AddMinutes(15), 401);
        high.OutsideSensorRange = SensorRangeSide.Above;
        SetupReadings(low, Reading(windowStart.AddMinutes(10), 100), high);

        var result = await _sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(20), [], CancellationToken.None);

        FactSnapshotPoint At(int minutes, decimal value) => new(windowStart.AddMinutes(minutes).ToMills(), value);
        result.FactTimelines["latest_glucose_is_below_sensor_range"].Should().Equal(At(5, 1m), At(10, 0m));
        result.FactTimelines["latest_glucose_is_above_sensor_range"].Should().Equal(At(5, 0m), At(15, 1m));
    }

    /// <summary>
    /// Staleness counts the minutes since the last reading, and is zero before the window's first
    /// reading, which reads as fresh (docs/alerts/engine-semantics.md §8).
    /// </summary>
    [NativeFact]
    public async Task FactTimelines_Staleness_IsMinutesSinceTheLastReadingAndZeroBeforeTheFirst()
    {
        var windowStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(Guid.NewGuid(), "<", 70m) });
        SetupReadings(Reading(windowStart.AddMinutes(7), 100));

        var result = await _sut.ReplayAsync(null, null, windowStart, windowStart.AddMinutes(20), [], CancellationToken.None);

        result.FactTimelines["staleness_minutes"].Should().Equal(
            new FactSnapshotPoint(windowStart.ToMills(), 0m),
            new FactSnapshotPoint(windowStart.AddMinutes(12).ToMills(), 5m),
            new FactSnapshotPoint(windowStart.AddMinutes(17).ToMills(), 10m));
    }

    /// <summary>
    /// <c>ReservoirIsLowerBound</c> is a bool fact projected to 0/1 by the Direct conversion.
    /// A capped reading ("50+") must surface in the <c>reservoir_is_lower_bound</c> timeline
    /// so the FE can distinguish it from an exact 50.0.
    /// </summary>
    [NativeFact]
    public async Task FactTimelines_ReservoirIsLowerBound_EmitsBoolAsOne()
    {
        var rule = new AlertRuleSnapshot(
            Guid.NewGuid(), Guid.NewGuid(), "reservoir-low", AlertConditionType.Reservoir,
            """{"schema_version":2,"operator":"<","value":10}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);
        var date = new DateOnly(2026, 4, 28);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());
        _reservoirEstimation.Setup(s => s.GetEstimateAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Nocturne.API.Services.Devices.ReservoirEstimate(
                50m, IsLowerBound: true, IsEstimated: false, IsUpperBound: false, Floor: null));

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.FactTimelines.Should().ContainKey("reservoir_is_lower_bound");
        result.FactTimelines["reservoir_is_lower_bound"].Select(p => p.Value).Should().Equal(1m);
    }

    /// <summary>
    /// <c>ReservoirIsUpperBound</c> surfaces in the <c>reservoir_is_upper_bound</c> timeline as 0/1,
    /// so the FE can tell an estimate that left basal uncounted from an exact level.
    /// </summary>
    [NativeFact]
    public async Task FactTimelines_ReservoirIsUpperBound_EmitsBoolAsOne()
    {
        var rule = new AlertRuleSnapshot(
            Guid.NewGuid(), Guid.NewGuid(), "reservoir-low", AlertConditionType.Reservoir,
            """{"schema_version":2,"operator":"<","value":10}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);
        var date = new DateOnly(2026, 4, 28);

        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { rule });
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());
        _reservoirEstimation.Setup(s => s.GetEstimateAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Nocturne.API.Services.Devices.ReservoirEstimate(
                50m, IsLowerBound: false, IsEstimated: true, IsUpperBound: true, Floor: 36.5m));

        var result = await _sut.ReplayAsync(date, "UTC", null, null, [], CancellationToken.None);

        result.FactTimelines.Should().ContainKey("reservoir_is_upper_bound");
        result.FactTimelines["reservoir_is_upper_bound"].Select(p => p.Value).Should().Equal(1m);
        result.FactTimelines["reservoir_is_lower_bound"].Select(p => p.Value).Should().Equal(0m);
        result.FactTimelines["reservoir_floor"].Select(p => p.Value).Should().Equal(36.5m);
    }

    /// <summary>The site's age reads in hours and the sensor's in days, each since its last change.</summary>
    [NativeFact]
    public async Task FactTimelines_SiteAndSensorAge_AreHoursAndDaysSinceTheChange()
    {
        var tick = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        AlertRuleSnapshot AgeRule(AlertConditionType type) => new(
            Guid.NewGuid(), Guid.NewGuid(), type.ToString(), type,
            """{"schema_version":2,"operator":">","minutes":14400}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { AgeRule(AlertConditionType.SiteAge), AgeRule(AlertConditionType.SensorAge) });
        SetupReadings();
        _deviceEventRepository.Setup(r => r.GetLatestOfAnyTypeAsync(
                It.IsAny<IReadOnlyCollection<DeviceEventType>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceEvent { Timestamp = tick.AddHours(-30), EventType = DeviceEventType.SiteChange });
        _deviceEventRepository.Setup(r => r.GetLatestByEventTypeAsync(
                DeviceEventType.SensorStart, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceEvent { Timestamp = tick.AddHours(-60), EventType = DeviceEventType.SensorStart });

        // Shorter than a sample, so the window holds one tick.
        var result = await _sut.ReplayAsync(null, null, tick, tick.AddMinutes(2), [], CancellationToken.None);

        result.FactTimelines.Should().ContainKeys("site_age_hours", "sensor_age_days");
        result.FactTimelines["site_age_hours"].Select(p => p.Value).Should().Equal(30m);
        result.FactTimelines["sensor_age_days"].Select(p => p.Value).Should().Equal(2.5m);
    }

    /// <summary>
    /// The engine replays the rule snapshots it is handed, so a dry-run override that tightens
    /// a stored rule's threshold is what it evaluates, not the stored row. The other stored rules are
    /// replayed as they are.
    /// </summary>
    [NativeFact]
    public async Task DryRunOverride_OfAStoredRule_ReplaysAsWritten()
    {
        var ruleId = Guid.NewGuid();
        var other = ThresholdRule(Guid.NewGuid(), ">", 80m);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ThresholdRule(ruleId, "<", 70m), other });
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { Reading(dayStart.AddHours(1), 90) });
        var ruleOverride = new ReplayRuleOverride(
            ruleId, "tightened", AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":100}""",
            AlertRuleSeverity.Warning, AllowThroughDnd: false, AutoResolveEnabled: false, AutoResolveParams: null);
        var result = await _sut.ReplayDryRunAsync(
            null, null, dayStart, dayStart.AddHours(2), ruleOverride, [], CancellationToken.None);

        result.Events.Should().BeEquivalentTo(
        [
            new AlertReplayEvent(dayStart.AddHours(1), ruleId, "tightened", AlertRuleSeverity.Warning, AlertReplayEventKind.Fired),
            new AlertReplayEvent(dayStart.AddHours(1), other.Id, other.Name, AlertRuleSeverity.Warning, AlertReplayEventKind.Fired),
        ]);
    }

    /// <summary>
    /// A dry run names no <c>supersedes</c>, so the stored rule's stands: the rule below it opens silently, as live.
    /// </summary>
    [NativeFact]
    public async Task DryRunOverride_OfARuleThatSupersedesAnother_StillSilencesIt()
    {
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var lower = ThresholdRule(Guid.NewGuid(), "<", 80m);
        var higher = ThresholdRule(Guid.NewGuid(), "<", 55m) with { Supersedes = [lower.Id] };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([lower, higher]);
        SetupReadings(Reading(dayStart.AddHours(1), 60));

        var result = await _sut.ReplayDryRunAsync(
            null, null, dayStart, dayStart.AddHours(2), LowDraft() with { Id = higher.Id }, [], CancellationToken.None);

        result.Events.Select(e => (e.RuleId, e.Kind)).Should().Equal(
            (higher.Id, AlertReplayEventKind.Fired), (lower.Id, AlertReplayEventKind.Superseded));
    }

    /// <summary>A new rule is replayed beside the saved ones, whether or not there are any.</summary>
    [NativeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DryRunOverride_OfANewRule_ReplaysItBesideTheStoredRules(bool stored)
    {
        var saved = ThresholdRule(Guid.NewGuid(), "<", 70m);
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored ? [saved] : []);
        SetupReadings(Reading(dayStart.AddHours(1), 60));

        var result = await _sut.ReplayDryRunAsync(
            null, null, dayStart, dayStart.AddHours(2), LowDraft(), [], CancellationToken.None);

        result.Events.Where(e => e.Kind == AlertReplayEventKind.Fired).Select(e => e.RuleName)
            .Should().BeEquivalentTo(stored ? ["draft", saved.Name] : new[] { "draft" });
    }

    /// <summary>
    /// Before the first reading the threshold is unknown (docs/alerts/engine-semantics.md §2.4), so
    /// whether the dry run fires there is decided by the rule's on_unknown, as live decides it.
    /// </summary>
    [NativeTheory]
    [InlineData(null, AlertRuleOnUnknown.Met, true)]
    [InlineData(null, AlertRuleOnUnknown.Hold, false)]
    [InlineData(AlertRuleOnUnknown.NotMet, AlertRuleOnUnknown.Met, false)]
    [InlineData(AlertRuleOnUnknown.Met, AlertRuleOnUnknown.Hold, true)]
    public async Task DryRunOverride_reads_an_unknown_root_through_its_on_unknown_or_the_stored_rules(
        string? overrideWord, string storedWord, bool firesOnTheGap)
    {
        var ruleId = Guid.NewGuid();
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var stored = ThresholdRule(ruleId, "<", 70m) with { OnUnknown = storedWord };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { stored });
        _alertRepository.Setup(r => r.GetRuleAsync(ruleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertRuleRecord(stored, null, true, null, null, []));
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { Reading(dayStart.AddHours(1), 90) });
        var ruleOverride = new ReplayRuleOverride(
            ruleId, "low", AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
            AlertRuleSeverity.Warning, AllowThroughDnd: false, AutoResolveEnabled: false, AutoResolveParams: null,
            OnUnknown: overrideWord);

        var result = await _sut.ReplayDryRunAsync(
            null, null, dayStart, dayStart.AddHours(2), ruleOverride, [], CancellationToken.None);

        result.Events.Any(e => e.RuleId == ruleId && e.Kind == AlertReplayEventKind.Fired)
            .Should().Be(firesOnTheGap);
    }

    /// <summary>
    /// Under <c>met</c> a stale reading fires (docs/alerts/engine-semantics.md §3), so the rule
    /// fires again after a false reading the first instant past its freshness bound: the
    /// override's own, else the stored rule's, else 12 minutes. Whether the override names its own
    /// <c>on_unknown</c> does not change that.
    /// </summary>
    [NativeTheory]
    [InlineData(null, null, null, 12)]
    [InlineData(null, null, 30, 30)]
    [InlineData(AlertRuleOnUnknown.Met, null, 30, 30)]
    [InlineData(null, 20, 30, 20)]
    public async Task DryRunOverride_reads_a_stale_reading_through_its_bound_or_the_stored_rules(
        string? overrideWord, int? overrideMinutes, int? storedMinutes, int boundMinutes)
    {
        var ruleId = Guid.NewGuid();
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var stored = ThresholdRule(ruleId, "<", 70m) with
        {
            OnUnknown = AlertRuleOnUnknown.Met,
            GlucoseFreshnessMinutes = storedMinutes,
        };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { stored });
        _alertRepository.Setup(r => r.GetRuleAsync(ruleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertRuleRecord(stored, null, true, null, null, []));
        var reading = dayStart.AddHours(1);
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { Reading(reading, 90) });
        var ruleOverride = new ReplayRuleOverride(
            ruleId, "low", AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
            AlertRuleSeverity.Warning, AllowThroughDnd: false, AutoResolveEnabled: false, AutoResolveParams: null,
            OnUnknown: overrideWord, GlucoseFreshnessMinutes: overrideMinutes);

        var result = await _sut.ReplayDryRunAsync(
            null, null, dayStart, dayStart.AddHours(2), ruleOverride, [], CancellationToken.None);

        result.Events.Where(e => e.RuleId == ruleId && e.Kind == AlertReplayEventKind.Fired && e.At > reading)
            .Select(e => e.At).Should().Equal(reading.AddMinutes(boundMinutes).AddTicks(1));
    }

    /// <summary>
    /// Replay ages a reading that arrived live from when it was stored, as live does
    /// (docs/alerts/engine-semantics.md §3, §8): under <c>met</c>, one uploaded 10 or 40 minutes
    /// late fires again only once 12 minutes have passed since its arrival. One stored 3 minutes
    /// before its timestamp, within the clock tolerance, is a live arrival aged from that arrival;
    /// one stored 10 minutes before it is past the tolerance, so it is aged from its timestamp.
    /// </summary>
    [NativeTheory]
    [InlineData(10, 10)]
    [InlineData(40, 40)]
    [InlineData(-3, -3)]
    [InlineData(-10, 0)]
    public async Task DryRunOverride_ages_a_live_upload_from_its_arrival(int delayMinutes, int agedFromMinutes)
    {
        var ruleId = Guid.NewGuid();
        var dayStart = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var stored = ThresholdRule(ruleId, "<", 70m) with { OnUnknown = AlertRuleOnUnknown.Met };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { stored });
        _alertRepository.Setup(r => r.GetRuleAsync(ruleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertRuleRecord(stored, null, true, null, null, []));
        var reading = dayStart.AddHours(1);
        var late = Reading(reading, 90);
        late.CreatedAt = reading.AddMinutes(delayMinutes);
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { late });
        var ruleOverride = new ReplayRuleOverride(
            ruleId, "low", AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
            AlertRuleSeverity.Warning, AllowThroughDnd: false, AutoResolveEnabled: false, AutoResolveParams: null);

        var result = await _sut.ReplayDryRunAsync(
            null, null, dayStart, dayStart.AddHours(2), ruleOverride, [], CancellationToken.None);

        result.Events.Where(e => e.RuleId == ruleId && e.Kind == AlertReplayEventKind.Fired && e.At > reading)
            .Select(e => e.At).Should().Equal(reading.AddMinutes(agedFromMinutes + 12).AddTicks(1));
    }

    // ── firing search ────────────────────────────────────────────────────────────────────────

    private static readonly DateTime SearchNow = new(2026, 4, 28, 12, 0, 0, DateTimeKind.Utc);

    private AlertReplayService FiringSearch(AlertEvaluationOptions? options = null, DateTime? now = null) =>
        new(
            _alertRepository.Object, _ruleRepository.Object,
            _dndWindows.Object,
            _glucoseRepository.Object,
            _enricher,
            _tenantAccessor,
            Options.Create(options ?? new AlertEvaluationOptions()),
            new RustAlertReplayEngine(new AlertEngineErrors(
                new Nocturne.API.Tests.Services.BackgroundServices.TestMeterFactory(), TimeProvider.System)),
            ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()),
            Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(),
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(now ?? SearchNow)));

    /// <summary>Serves each replay window the readings inside it, as the repository does.</summary>
    private void SetupReadingsByWindow(params SensorGlucose[] readings) =>
        _glucoseRepository.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .Returns((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _,
                    DateTime? after, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                Task.FromResult<IEnumerable<SensorGlucose>>(readings
                    .Where(r => r.Timestamp >= from && r.Timestamp < to && (after is null || r.Timestamp > after))
                    .OrderBy(r => r.Timestamp)
                    .ToList()));

    private static ReplayRuleOverride LowDraft() => new(
        Id: null, "draft", AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
        AlertRuleSeverity.Warning, AllowThroughDnd: false, AutoResolveEnabled: false, AutoResolveParams: null);

    private static ReplayRuleOverride DraftWhileFiring(Guid other, int forMinutes = 0) => LowDraft() with
    {
        ConditionType = AlertConditionType.AlertState,
        ConditionParams = $$"""{"schema_version":2,"alert_id":"{{other}}","state":"firing"{{(forMinutes > 0 ? $",\"for_minutes\":{forMinutes}" : "")}}}""",
    };

    [NativeFact]
    public async Task FindFirings_ReportsEveryFiringNewestFirst()
    {
        var recent = SearchNow.AddHours(-2);
        var older = SearchNow.AddDays(-3).AddHours(-2);
        SetupReadingsByWindow(
            Reading(older, 65), Reading(older.AddMinutes(30), 95),
            Reading(recent, 60), Reading(recent.AddMinutes(30), 95));

        var result = await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: false, CancellationToken.None);

        result.Firings.Select(f => f with { EndedAt = null }).Should().Equal(
            new AlertFiring(recent, AlertReplayEventKind.Fired),
            new AlertFiring(older, AlertReplayEventKind.Fired));
        result.Total.Should().Be(2);
        result.HasReadings.Should().BeTrue();
        result.SearchedTo.Should().Be(SearchNow);
        result.SearchedFrom.Should().Be(SearchNow.AddDays(-14));
    }

    /// <summary>
    /// Each searched day is its own replay, which starts the rule from rest. A low that runs across
    /// the boundary between two days is one firing, at the time it began.
    /// </summary>
    [NativeFact]
    public async Task FindFirings_ALowAcrossADayBoundaryIsOneFiring()
    {
        var began = SearchNow.AddHours(-25);
        var low = Enumerable.Range(0, 25).Select(i => Reading(began.AddMinutes(i * 5), 60));
        SetupReadingsByWindow([.. low, Reading(began.AddMinutes(125), 95)]);

        var result = await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: false, CancellationToken.None);

        result.Firings.Select(f => f with { EndedAt = null }).Should().Equal(new AlertFiring(began, AlertReplayEventKind.Fired));
    }

    /// <summary>
    /// The day a low begins in is replayed to its end only, so the end comes from the day after, or from the one after
    /// that. One still low at the end of the search has none.
    /// </summary>
    [NativeTheory]
    [InlineData(25, 2.0)]
    [InlineData(25, 24.5)]
    [InlineData(49, 48.5)]
    [InlineData(2, 1.0)]
    [InlineData(25, null)]
    public async Task FindFirings_GivesTheEndOfALowWhicheverSearchedDayItIsIn(double beganHoursAgo, double? lastedHours)
    {
        var began = SearchNow.AddHours(-beganHoursAgo);
        var ended = began.AddHours(lastedHours ?? 100);
        var lows = Enumerable.Range(0, 2000).Select(i => began.AddMinutes(i * 5)).TakeWhile(at => at < ended && at < SearchNow);
        SetupReadingsByWindow([.. lows.Select(at => Reading(at, 60)), Reading(ended, 95)]);

        var result = await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: false, CancellationToken.None);

        var firing = result.Firings.Should().ContainSingle().Subject;
        firing.At.Should().Be(began);
        if (ended < SearchNow)
            firing.EndedAt.Should().BeCloseTo(ended, TimeSpan.FromMilliseconds(1));
        else
            firing.EndedAt.Should().BeNull();
    }

    [NativeFact]
    public async Task FindFirings_TwoLowsOfOneDay_AreNewestFirstAndOneThatBeginsWhereTwoDaysMeetIsFoundOnce()
    {
        var boundary = SearchNow.AddDays(-1);
        var recent = SearchNow.AddHours(-2);
        SetupReadingsByWindow(
            Reading(boundary, 60), Reading(boundary.AddMinutes(30), 95),
            Reading(recent, 60), Reading(recent.AddMinutes(30), 95));

        var result = await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: false, CancellationToken.None);

        result.Firings.Select(f => f with { EndedAt = null }).Should().Equal(
            new AlertFiring(recent, AlertReplayEventKind.Fired),
            new AlertFiring(boundary, AlertReplayEventKind.Fired));
    }

    [NativeFact]
    public async Task FindFirings_EvaluatesTheDraftWithoutTheSavedRules()
    {
        SetupReadingsByWindow(Reading(SearchNow.AddHours(-2), 60));

        await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: false, CancellationToken.None);

        _alertRepository.Verify(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// "Low backup" waits until "Low" was delivered. In a replay "Low" is delivered when it opens, if a channel its
    /// opening goes to reaches somebody outside the app.
    /// </summary>
    [NativeTheory]
    [InlineData(new[] { ChannelType.InApp, ChannelType.TelegramDm }, new[] { 0, 0 }, false)]
    [InlineData(new[] { ChannelType.TelegramDm }, new[] { 2 }, false)]
    [InlineData(new[] { ChannelType.InApp }, new[] { 0 }, true)]
    [InlineData(new[] { ChannelType.InApp, ChannelType.TelegramDm }, new[] { 0, 2 }, true)]
    [InlineData(new ChannelType[0], new int[0], true)]
    [InlineData(new[] { ChannelType.DeviceAction, ChannelType.TelegramDm }, new[] { 0, 1 }, false)]
    [InlineData(new[] { ChannelType.DeviceAction }, new[] { 0 }, true)]
    public async Task A_replayed_alert_with_no_channel_outside_the_app_holds_back_no_rule_that_waits_for_its_delivery(
        ChannelType[] types, int[] levels, bool backupFires)
    {
        var low = ThresholdRule(Guid.NewGuid(), "<", 70m);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { low });
        _ruleRepository
            .Setup(r => r.GetChannelsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(low.Id)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>
            {
                [low.Id] = [.. types.Select((type, n) => new AlertRuleChannelSnapshot(
                    Guid.NewGuid(), low.Id, type, type == ChannelType.DeviceAction ? DeviceKinds.Tv : "1", null, n, FromLevel: levels[n]))],
            });
        var at = SearchNow.AddHours(-2);
        SetupReadingsByWindow(Reading(at, 60), Reading(at.AddMinutes(30), 95));
        var backup = LowDraft() with
        {
            ConditionType = AlertConditionType.Composite,
            ConditionParams = $$$"""
                {"schema_version":2,"operator":"and","conditions":[
                  {"type":"threshold","threshold":{"operator":"<","value":70}},
                  {"type":"not","not":{"child":{"type":"alert_state","alert_state":{"alert_id":"{{{low.Id}}}","state":"delivered"} } } } ]}
                """,
        };

        var searched = await FiringSearch().FindFiringsAsync(backup, lastDayOnly: true, CancellationToken.None);
        var replayed = await FiringSearch().ReplayDryRunAsync(null, null, at.AddHours(-1), at.AddHours(1), backup, [], CancellationToken.None);

        searched.Total.Should().Be(backupFires ? 1 : 0);
        replayed.Events.Count(e => e.RuleId != low.Id && e.Kind == AlertReplayEventKind.Fired).Should().Be(searched.Total);
    }

    /// <summary>A draft over another alert's state is searched with that rule replayed, whose own firings are not the draft's.</summary>
    [NativeFact]
    public async Task FindFirings_ADraftOverAnotherAlertReportsOnlyItsOwnFirings()
    {
        var parent = ThresholdRule(Guid.NewGuid(), "<", 70m);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { parent });
        var low = SearchNow.AddHours(-2);
        SetupReadingsByWindow(Reading(low, 60), Reading(low.AddMinutes(30), 95));

        var result = await FiringSearch().FindFiringsAsync(DraftWhileFiring(parent.Id), lastDayOnly: true, CancellationToken.None);

        result.Firings.Select(f => f with { EndedAt = null }).Should().Equal(new AlertFiring(low, AlertReplayEventKind.Fired));
        result.Total.Should().Be(1);
    }

    [NativeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindFirings_ALowInTheFirstHourOfTheSearchIsReportedWhenItHappened(bool imported)
    {
        var low = SearchNow.AddHours(-23);
        var stored = imported ? TimeSpan.FromHours(20) : TimeSpan.Zero;
        SensorGlucose[] readings = [Arriving(low, 60, stored), Arriving(low.AddMinutes(30), 95, stored)];
        SetupReadingsByWindow(readings);
        if (imported)
            SetupImported(readings);

        var result = await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: true, CancellationToken.None);

        result.Firings.Select(f => f with { EndedAt = null }).Should().Equal(new AlertFiring(low, AlertReplayEventKind.Fired));
    }

    /// <summary>
    /// The saved rule closes while a rule that is deleted now is not firing. Live does not use such a
    /// tree (docs/alerts/engine-semantics.md §1.4), so the saved alert stays open and the draft over it fires.
    /// </summary>
    [NativeFact]
    public async Task FindFirings_ADraftOverAnAlertWhoseAutoResolveReadsADeletedRuleIsFound()
    {
        var gone = Guid.NewGuid();
        var parent = ThresholdRule(Guid.NewGuid(), "<", 70m) with
        {
            AutoResolveEnabled = true,
            AutoResolveParams = AlertStateTrees.NotFiring(gone),
        };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([parent]);
        _alertRepository.Setup(r => r.GetDeletedRuleIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { gone });
        var low = SearchNow.AddHours(-2);
        SetupReadingsByWindow([.. Enumerable.Range(0, 5).Select(i => Reading(low.AddMinutes(5 * i), 60)), Reading(low.AddMinutes(25), 95)]);

        var result = await FiringSearch().FindFiringsAsync(
            DraftWhileFiring(parent.Id, forMinutes: 10), lastDayOnly: true, CancellationToken.None);

        result.Firings.Select(f => f with { EndedAt = null }).Should().Equal(new AlertFiring(low.AddMinutes(10), AlertReplayEventKind.Fired));
    }

    [NativeFact]
    public async Task FindFirings_AnOpeningUnderARuleThatSupersedesItIsReportedAsSuperseded()
    {
        var draft = Guid.NewGuid();
        var higher = ThresholdRule(Guid.NewGuid(), "<", 70m) with { Supersedes = [draft] };
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([higher]);
        var low = SearchNow.AddHours(-2);
        SetupReadingsByWindow(Reading(low, 60), Reading(low.AddMinutes(30), 95));

        var result = await FiringSearch().FindFiringsAsync(
            DraftWhileFiring(higher.Id) with { Id = draft }, lastDayOnly: true, CancellationToken.None);

        result.Firings.Select(f => f with { EndedAt = null }).Should().Equal(new AlertFiring(low, AlertReplayEventKind.Superseded));
        result.Total.Should().Be(1);
    }

    [NativeFact]
    public async Task FindFirings_OfMoreThanFiftyFirings_ListsTheFiftyNewestAndCountsThemAll()
    {
        var newest = SearchNow.AddHours(-1);
        var lows = Enumerable.Range(0, 51).Select(i => newest.AddMinutes(-20 * i)).ToList();
        SetupReadingsByWindow([.. lows.SelectMany(at => new[] { Reading(at, 60), Reading(at.AddMinutes(10), 95) })]);

        var result = await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: true, CancellationToken.None);

        result.Total.Should().Be(51);
        result.Firings.Select(f => f.At).Should().Equal(lows.Take(50));
    }

    [NativeFact]
    public async Task FindFirings_BetweenTwoSamples_SearchesUpToTheOneBefore()
    {
        SetupReadingsByWindow();

        var result = await FiringSearch(now: SearchNow.AddMinutes(3)).FindFiringsAsync(LowDraft(), lastDayOnly: true, CancellationToken.None);

        (result.SearchedFrom, result.SearchedTo).Should().Be((SearchNow.AddDays(-1), SearchNow));
    }

    [NativeFact]
    public async Task FindFirings_AReaderLimitedToADaySearchesThatDayOnly()
    {
        SetupReadingsByWindow(Reading(SearchNow.AddDays(-3), 60), Reading(SearchNow.AddHours(-2), 60));

        var result = await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: true, CancellationToken.None);

        result.SearchedFrom.Should().Be(SearchNow.AddDays(-1));
        result.Firings.Select(f => f with { EndedAt = null }).Should().Equal(new AlertFiring(SearchNow.AddHours(-2), AlertReplayEventKind.Fired));
    }

    [NativeFact]
    public async Task FindFirings_OutOfTime_ReportsTheSpanItCovered()
    {
        SetupReadingsByWindow(Reading(SearchNow.AddDays(-3), 60));
        var outOfTime = new AlertEvaluationOptions { FiringSearchBudget = TimeSpan.FromTicks(-1) };

        var result = await FiringSearch(outOfTime).FindFiringsAsync(LowDraft(), lastDayOnly: false, CancellationToken.None);

        result.SearchedFrom.Should().Be(SearchNow.AddDays(-1));
        result.Firings.Should().BeEmpty();
    }

    [NativeFact]
    public async Task FindFirings_NoReadings_SaysSo()
    {
        SetupReadingsByWindow();

        var result = await FiringSearch().FindFiringsAsync(LowDraft(), lastDayOnly: false, CancellationToken.None);

        result.HasReadings.Should().BeFalse();
        result.Total.Should().Be(0);
    }

    /// <summary>
    /// Two overlapping CGMs, the primary with a silence, error values and a late upload, one of its readings a copy
    /// deduplication hides: at every tick replay reads the reading live selects then, with the recent readings of its
    /// CGM.
    /// </summary>
    [NativeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_a_primary_cgm_each_tick_reads_what_live_selected(bool named)
    {
        var start = new DateTime(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
        var (dexcom, libre) = (Guid.NewGuid(), Guid.NewGuid());
        SensorGlucose Of(Guid device, SensorGlucose reading)
        {
            reading.PatientDeviceId = device;
            return reading;
        }
        var hidden = Of(dexcom, Reading(start.AddMinutes(41), 95));
        SensorGlucose[] canonical =
        [
            Of(dexcom, Reading(start.AddMinutes(1), 90)),
            Of(libre, Reading(start.AddMinutes(3), 70)),
            Of(dexcom, Reading(start.AddMinutes(6), 88)),
            Of(libre, Reading(start.AddMinutes(8), 66)),
            Of(dexcom, Reading(start.AddMinutes(11), 0)),
            Of(libre, Reading(start.AddMinutes(13), 62)),
            Of(libre, Reading(start.AddMinutes(17), 60)),
            Of(libre, Reading(start.AddMinutes(23), 58)),
            Of(dexcom, Arriving(start.AddMinutes(26), 80, TimeSpan.FromMinutes(3))),
            Of(libre, Reading(start.AddMinutes(28), 57)),
            Of(libre, Reading(start.AddMinutes(39), 61)),
        ];
        SetupReadings(canonical);
        _glucoseRepository.Setup(r => r.GetHiddenAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([(hidden, null)]);
        _alertRepository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new AlertRuleSnapshot(Guid.NewGuid(), Guid.NewGuid(), "fall", AlertConditionType.GlucoseChange,
                    """{"schema_version":2,"operator":"<=","value":-30,"window_minutes":15}""", AlertRuleSeverity.Warning, "{}", 0,
                    AutoResolveEnabled: false, AutoResolveParams: null),
            });
        var primaryCgm = new Mock<Nocturne.API.Services.Glucose.IPrimaryCgm>();
        primaryCgm.Setup(p => p.InUseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(named ? dexcom : null);
        var engine = new CapturingReplayEngine();
        var sut = new AlertReplayService(
            _alertRepository.Object, _ruleRepository.Object, _dndWindows.Object, _glucoseRepository.Object, _enricher,
            _tenantAccessor, Options.Create(new AlertEvaluationOptions()), engine, ScopeClassifier,
            new ImportedHistory(_glucoseRepository.Object, new Mock<Nocturne.Core.Contracts.Auth.IOAuthGrantRepository>().Object, TestTenantCache.Create()),
            primaryCgm.Object, TimeProvider.System);

        await sut.ReplayAsync(null, null, start, start.AddMinutes(60), [], CancellationToken.None);

        async Task<SensorGlucose?> LiveAt(DateTime now)
        {
            var arrived = canonical.Where(r => r.CreatedAt <= now).ToList();
            var live = new Mock<Nocturne.Core.Contracts.Glucose.ICanonicalGlucoseService>();
            live.Setup(c => c.GetLatestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(arrived.MaxBy(r => r.Timestamp));
            if (named)
                live.Setup(c => c.GetPrimaryAsync(now, It.IsAny<CancellationToken>())).ReturnsAsync(arrived.Append(hidden)
                    .Where(r => r.PatientDeviceId == dexcom && r.HasUsableValue() && r.CreatedAt <= now
                        && r.Timestamp >= now.AddMinutes(-12) && r.Timestamp <= now)
                    .MaxBy(r => r.Timestamp));
            return (await AlertReadings.SelectAsync(live.Object, now, CancellationToken.None)).Selected;
        }

        foreach (var tick in engine.Input!.Ticks)
        {
            var selected = await LiveAt(tick.At);
            var because = $"live at {(tick.At - start).TotalMinutes:F2} min selected {selected?.Mgdl}";
            tick.Context.LatestTimestamp.Should().Be(selected?.Timestamp, because);
            tick.Context.LatestValue.Should().Be(selected?.HasUsableValue() == true ? (decimal)selected.Mgdl : null, because);
            if (selected?.HasUsableValue() == true)
                tick.Context.GlucoseSeries.Select(p => (double)p.Mgdl).Should().Equal(
                    canonical.Append(hidden)
                        .Where(r => r.PatientDeviceId == selected.PatientDeviceId && r.HasUsableValue()
                            && r.Timestamp <= selected.Timestamp && r.CreatedAt <= tick.At)
                        .OrderBy(r => r.Timestamp).Select(r => r.Mgdl), because);
        }

        var silentFrom = start.AddMinutes(18).AddMilliseconds(1);
        engine.Input.Ticks.Any(t => t.At == silentFrom && t.Reading).Should().Be(named);
        engine.Input.Ticks.Any(t => t.At == start.AddMinutes(41) && t.Reading).Should().Be(named);
    }
}
