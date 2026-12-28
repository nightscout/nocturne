using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// Drives <see cref="AlertSweepJob"/>'s snooze pass end to end over mocked
/// persistence and glucose, with the real engine evaluating snooze conditions. A snooze that is not
/// extended is handed to <see cref="IAlertSnoozeService.ResumeAsync"/>, which ends it, and no
/// extension may be, so <see cref="ShouldBeCleared"/> and <see cref="ShouldBeExtended"/> check that too.
/// </summary>
[Trait("Category", "Unit")]
public class AlertSweepJobSnoozeTests
{
    private static readonly DateTime Now = new(2026, 9, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly DateTime Lapsed = Now.AddMinutes(-1);

    private const string LowRule = """{"schema_version":2,"operator":"<","value":70}""";
    private const string HighRule = """{"schema_version":2,"operator":">","value":180}""";

    private readonly Mock<IAlertRepository> _repository = AlertSweepRuns.Repository(Tenant, () => Now.AddMinutes(-1));
    private readonly Mock<ICanonicalGlucoseService> _canonical = new();
    private readonly Mock<IAlertOrchestrator> _orchestrator = new();
    private readonly List<Extension> _updates = [];
    private Func<Guid, bool> _extendLostFor = _ => false;
    private Func<Guid, bool> _extendThrowsFor = _ => false;
    private readonly List<SensorContext> _enricherInputs = [];
    private readonly List<IReadOnlyList<AlertRuleSnapshot>> _enrichedFor = [];
    private readonly List<(Guid InstanceId, Guid TenantId, string? AuditEndpoint)> _resumed = [];
    private Func<Guid, bool> _resumeThrowsFor = _ => false;
    private Action<Guid> _onResume = _ => { };
    private Action _onEnrich = () => { };
    private List<SensorGlucose> _readings = [];

    public AlertSweepJobSnoozeTests()
    {
        _repository
            .Setup(r => r.ExtendLapsedSnoozeAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, DateTime lapsed, DateTime until, int count, DateTime _, CancellationToken _) =>
            {
                if (_extendThrowsFor(id)) throw new DbUpdateException("store down");
                if (_extendLostFor(id)) return false;
                _updates.Add(new Extension(id, lapsed, until, count));
                return true;
            });
        _canonical
            .Setup(c => c.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime since, CancellationToken _) =>
                _readings.Where(r => r.Timestamp >= since).OrderByDescending(r => r.Timestamp).ToList());
        _canonical.LooksBackOver(() => _readings);
        _canonical
            .Setup(c => c.GetLatestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _readings.MaxBy(r => r.Timestamp));
        _canonical
            .Setup(c => c.GetLatestAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime notAfter, CancellationToken _) =>
                _readings.Where(r => r.Timestamp <= notAfter).MaxBy(r => r.Timestamp));
        _canonical
            .Setup(c => c.GetStreamPredecessorAsync(It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorGlucose reading, DateTime since, CancellationToken _) => _readings
                .Where(r => r.Timestamp < reading.Timestamp && r.Timestamp >= since)
                .MaxBy(r => r.Timestamp));
        _canonical
            .Setup(c => c.GetStreamSeriesAsync(It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorGlucose newest, DateTime since, CancellationToken _) => _readings
                .Where(r => r.Timestamp <= newest.Timestamp && r.Timestamp >= since)
                .OrderBy(r => r.Timestamp)
                .Select(r => (r, (Guid?)null))
                .ToList());
    }

    private static SnoozedInstanceSnapshot Instance(
        string clientConfiguration,
        int snoozeCount = 1,
        AlertConditionType type = AlertConditionType.Threshold,
        string conditionParams = LowRule,
        DateTime? excursionEndedAt = null)
        => new(Guid.NewGuid(), Tenant, Guid.NewGuid(), "triggered", Lapsed, snoozeCount,
            Guid.NewGuid(), type, conditionParams, clientConfiguration,
            excursionEndedAt, HysteresisStartedAt: null, AcknowledgedAt: null);

    private static SensorGlucose Reading(double minutesAgo, double mgdl, double? trendRate = null) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = Now.AddMinutes(-minutesAgo),
        CreatedAt = Now.AddMinutes(-minutesAgo),
        Mgdl = mgdl,
        TrendRate = trendRate,
    };

    private void FiveMinuteReadings(double tMinus10, double tMinus5, double latest, double ageMinutes = 1)
        => _readings =
        [
            Reading(ageMinutes + 10, tMinus10),
            Reading(ageMinutes + 5, tMinus5),
            Reading(ageMinutes, latest, trendRate: (latest - tMinus5) / 5),
        ];

    private async Task SweepAsync(params SnoozedInstanceSnapshot[] instances)
    {
        _repository
            .Setup(r => r.GetExpiredSnoozedInstancesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(instances);

        var enricher = new Mock<ISensorContextEnricher>();
        enricher
            .Setup(e => e.EnrichAsync(
                It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
            .Callback<SensorContext, IEnumerable<AlertRuleSnapshot>, CancellationToken>(
                (ctx, rules, _) =>
                {
                    _enricherInputs.Add(ctx);
                    _enrichedFor.Add([.. rules]);
                    _onEnrich();
                })
            .Returns(async (SensorContext ctx, IEnumerable<AlertRuleSnapshot> _, CancellationToken ct) =>
                RecentReadings.NewestOf(ctx) is { } newest
                    ? ctx with { GlucoseSeries = await RecentReadings.ReadAsync(newest, _canonical.Object, ct) }
                    : ctx);

        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(_repository.Object);
        services.AddSingleton(_canonical.Object);
        services.AddSingleton(EvaluatedReadings.EveryNewest(_canonical.Object, clock));
        services.AddSingleton(enricher.Object);
        services.AddSingleton(_orchestrator.Object);
        services.AddSweepServices();
        services.AddSingleton<Nocturne.Core.Contracts.Repositories.IAlertTrackerRepository>(
            new InMemoryTrackerRepository(instances.Select(i => new AlertRule
            {
                Id = i.AlertRuleId,
                ClientConfiguration = i.ClientConfiguration,
            })));
        services.AddSingleton<AlertRuleEvaluationGate>();
        services.AddScoped<ExcursionTracker>();
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped<IAlertSnoozeService>(sp =>
        {
            var snooze = new Mock<IAlertSnoozeService>();
            snooze
                .Setup(s => s.ResumeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid id, CancellationToken _) =>
                {
                    _onResume(id);
                    if (_resumeThrowsFor(id)) throw new InvalidOperationException("resume failed");
                    _resumed.Add((id,
                        sp.GetRequiredService<ITenantAccessor>().TenantId,
                        sp.GetRequiredService<IAuditContext>().Endpoint));
                    return true;
                });
            return snooze.Object;
        });
        services.AddScoped<IAuditContext, AuditContext>();
        services.AddMetrics();
        services.AddSingleton<AlertEngineErrors>();
        services.AddSingleton<ConditionVersionLog>();
        services.AddSingleton<NotTrueRecordingFloor>();
        services.AddScoped<IAlertEvaluationEngine, RustBackedAlertEngine>();

        await using var provider = services.BuildServiceProvider();
        await new AlertSweepJob(NullLogger<AlertSweepJob>.Instance).RunAsync(provider, Tenant, clock.GetUtcNow());
    }

    private sealed record Extension(Guid Id, DateTime LapsedUntil, DateTime SnoozedUntil, int SnoozeCount);

    private Extension UpdateFor(SnoozedInstanceSnapshot instance)
        => _updates.Should().ContainSingle(u => u.Id == instance.InstanceId).Subject;

    private void ShouldBeExtended(SnoozedInstanceSnapshot instance, int? minutes = null)
    {
        var update = UpdateFor(instance);
        update.LapsedUntil.Should().Be(instance.SnoozedUntil, "the extension is conditioned on the lapse the sweep read");
        update.SnoozedUntil.Should().Be(Now.AddMinutes(minutes ?? Lifecycles.DefaultPolicy.ExtendMinutes));
        update.SnoozeCount.Should().Be(instance.SnoozeCount + 1);
        _resumed.Should().NotContain(r => r.InstanceId == instance.InstanceId, "an extension keeps the alert silent");
    }

    private void ShouldBeCleared(SnoozedInstanceSnapshot instance)
    {
        _updates.Should().NotContain(u => u.Id == instance.InstanceId, "the resume ends the snooze in its own write");
        _resumed.Should().ContainSingle(r => r.InstanceId == instance.InstanceId, "a lapsed snooze is resumed")
            .Which.TenantId.Should().Be(instance.TenantId);
    }

    private const string SmartOn = """{"snooze":{"smartSnooze":true}}""";

    // ---- trend fallback ----

    [NativeFact]
    public async Task LowSnooze_NoiseLevelRise_IsNotExtended()
    {
        FiveMinuteReadings(60, 60.5, 61);
        var instance = Instance(SmartOn);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task LowSnooze_GenuineRise_IsExtended()
    {
        FiveMinuteReadings(58, 60, 65);
        var instance = Instance("""{"snooze":{"smartSnooze":true,"smartSnoozeExtendMinutes":7}}""");

        await SweepAsync(instance);

        ShouldBeExtended(instance, minutes: 7);
    }

    [NativeFact]
    public async Task ASnoozeWhoseExcursionHasEnded_IsResumedRatherThanExtended()
    {
        FiveMinuteReadings(58, 60, 65);
        var instance = Instance(SmartOn, excursionEndedAt: Now.AddMinutes(-2));

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task AnExtensionThatLostItsLapse_DoesNotResumeTheInstance()
    {
        FiveMinuteReadings(58, 60, 65);
        var instance = Instance(SmartOn);
        _extendLostFor = id => id == instance.InstanceId;

        await SweepAsync(instance);

        _repository.Verify(r => r.ExtendLapsedSnoozeAsync(
            instance.InstanceId, Lapsed, It.IsAny<DateTime>(), instance.SnoozeCount + 1, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _resumed.Should().NotContain(r => r.InstanceId == instance.InstanceId, "the writer that replaced the lapse owns the instance");
    }

    /// <summary>
    /// The first alert's resume sends it, which takes as long as its slowest channel, and a lower reading
    /// is stored meanwhile. The second was read as rising, and is falling again by the time it is decided.
    /// </summary>
    [NativeFact]
    public async Task ASnoozeIsNotExtendedOnAReadingALowerOneReplaced_AndTheNextRunDecidesIt()
    {
        FiveMinuteReadings(58, 60, 65);
        var sent = Instance(SmartOn, excursionEndedAt: Now.AddMinutes(-2));
        var rising = Instance(SmartOn);
        _onResume = id =>
        {
            if (id == sent.InstanceId) _readings.Add(Reading(0, 52, trendRate: -13));
        };

        await SweepAsync(sent, rising);

        _updates.Should().BeEmpty("the reading it was decided from is no longer the newest");
        _resumed.Should().NotContain(r => r.InstanceId == rising.InstanceId, "the lapse is left for the next run");

        await SweepAsync(rising);

        ShouldBeCleared(rising);
    }

    [NativeFact]
    public async Task ASnoozeDecidedOnItsConditions_IsNotExtendedOnAReadingALowerOneReplaced()
    {
        _readings = [Reading(4, 72)];
        var instance = Instance(ExtendWhileAbove65);
        _onEnrich = () => _readings.Add(Reading(0, 50));

        await SweepAsync(instance);

        _updates.Should().BeEmpty();
        _resumed.Should().BeEmpty();
    }

    /// <summary>
    /// The conditions read the newest reading however old it is, so one stored late, too old for the trend,
    /// still replaces what they were decided from.
    /// </summary>
    [NativeFact]
    public async Task ASnoozeDecidedOnItsConditions_IsNotExtendedOnceAnOlderReadingThanTheTrendsArrives()
    {
        var late = RustAlertEngine.SnoozeTrendHistory().TotalMinutes + 5;
        _readings = [Reading(late + 60, 90)];
        var instance = Instance($$$"""
            {"snooze":{"smartSnooze":true,"conditions":[
              {"schema_version":2,"type":"signal_loss","signal_loss":{"timeout_minutes":{{{(int)late + 30}}} }}]}}
            """);
        _onEnrich = () => _readings.Add(Reading(late, 60));

        await SweepAsync(instance);

        _updates.Should().BeEmpty();
        _resumed.Should().BeEmpty();
    }

    [NativeFact]
    public async Task AnExtensionWhoseReadingsCannotBeReadAgain_LeavesTheSnoozeLapsed()
    {
        FiveMinuteReadings(58, 60, 65);
        var instance = Instance(SmartOn);
        _canonical
            .SetupSequence(c => c.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_readings.OrderByDescending(r => r.Timestamp).ToList())
            .ThrowsAsync(new DbUpdateException("store down"));

        await SweepAsync(instance);

        _updates.Should().BeEmpty();
        _resumed.Should().BeEmpty();
    }

    [NativeFact]
    public async Task AnExtensionWhoseWriteFails_LeavesTheSnoozeLapsedAndSendsNothing()
    {
        FiveMinuteReadings(58, 60, 65);
        var failing = Instance(SmartOn);
        var next = Instance(SmartOn);
        _extendThrowsFor = id => id == failing.InstanceId;

        await SweepAsync(failing, next);

        _updates.Should().NotContain(u => u.Id == failing.InstanceId);
        _resumed.Should().NotContain(r => r.InstanceId == failing.InstanceId, "a lapse whose decision was not stored is decided again next run");
        ShouldBeExtended(next);
    }

    [NativeFact]
    public async Task LowSnooze_AReadingDatedAhead_DoesNotReachTheTrendGate()
    {
        FiveMinuteReadings(58, 60, 65);
        _readings.Add(Reading(-60, 40));
        var instance = Instance(SmartOn);

        await SweepAsync(instance);

        ShouldBeExtended(instance);
    }

    [NativeFact]
    public async Task HighSnooze_SmallFall_IsExtended_WhereTheSameRiseWouldNotHoldALow()
    {
        FiveMinuteReadings(200, 200, 198.5);
        var high = Instance(SmartOn, conditionParams: HighRule);
        await SweepAsync(high);
        ShouldBeExtended(high);

        _updates.Clear();
        FiveMinuteReadings(60, 60, 61.5);
        var low = Instance(SmartOn);
        await SweepAsync(low);
        ShouldBeCleared(low);
    }

    [NativeFact]
    public async Task HighSnooze_ASensorErrorReading_IsNotAFall()
    {
        FiveMinuteReadings(200, 200, 0);
        var instance = Instance(SmartOn, conditionParams: HighRule);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task LowSnooze_AReadingTheSensorMarkedInvalid_IsNotARise()
    {
        FiveMinuteReadings(60, 60, 90);
        _readings[^1].Quality = SensorGlucoseQuality.Invalid;
        var instance = Instance(SmartOn);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task StaleReadings_ClearTheSnooze()
    {
        FiveMinuteReadings(50, 60, 75, ageMinutes: 20);
        var instance = Instance(SmartOn);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task NoReadings_ClearTheSnooze()
    {
        _readings = [];
        var instance = Instance(SmartOn);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task GlucoseLoadFailure_ClearsTheSnooze()
    {
        _canonical
            .Setup(c => c.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        var instance = Instance(SmartOn);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task NonThresholdRuleWithoutConditions_ClearsTheSnooze()
    {
        FiveMinuteReadings(50, 60, 75);
        var instance = Instance(SmartOn, type: AlertConditionType.Composite,
            conditionParams: """{"schema_version":2,"operator":"and","conditions":[]}""");

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task SmartSnoozeOff_ClearsTheSnooze()
    {
        FiveMinuteReadings(50, 60, 75);
        var instance = Instance("""{"snooze":{"smartSnooze":false}}""");

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    // ---- maxCount ----

    [NativeFact]
    public async Task MaxCountReached_ClearsEvenOnAGenuineRise()
    {
        FiveMinuteReadings(50, 60, 75);
        var instance = Instance("""{"snooze":{"smartSnooze":true,"maxCount":2}}""", snoozeCount: 2);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task MaxCountOmitted_DefaultsToThree()
    {
        FiveMinuteReadings(50, 60, 75);
        var belowCap = Instance(SmartOn, snoozeCount: 2);
        var atCap = Instance(SmartOn, snoozeCount: 3);

        await SweepAsync(belowCap, atCap);

        ShouldBeExtended(belowCap);
        ShouldBeCleared(atCap);
    }

    // ---- snooze conditions see the glucose value ----

    private const string ExtendWhileAbove65 = """
        {"snooze":{"smartSnooze":true,"conditions":[
          {"schema_version":2,"type":"threshold","threshold":{"operator":">","value":65}}]}}
        """;

    [NativeFact]
    public async Task ThresholdCondition_SeesTheFreshCanonicalValue()
    {
        _readings = [Reading(2, 72, trendRate: 1.5)];
        var instance = Instance(ExtendWhileAbove65);

        await SweepAsync(instance);

        ShouldBeExtended(instance);
        var context = _enricherInputs.Should().ContainSingle().Subject;
        context.LatestValue.Should().Be(72m);
        context.LatestTimestamp.Should().Be(Now.AddMinutes(-2));
        context.TrendRate.Should().Be(1.5m);
    }

    [NativeFact]
    public async Task The_context_is_enriched_for_the_stored_conditions_of_every_lapsed_snooze()
    {
        _readings = [Reading(2, 72)];
        var one = Instance("""
            {"snooze":{"smartSnooze":true,"conditions":[
              {"schema_version":2,"type":"iob","iob":{"operator":">","value":1}}]}}
            """);
        var two = Instance("""
            {"snooze":{"smartSnooze":true,"conditions":[
              {"schema_version":2,"type":"cob","cob":{"operator":">","value":10}},
              {"schema_version":2,"type":"threshold","threshold":{"operator":">","value":65}}]}}
            """);

        await SweepAsync(one, two, Instance(SmartOn));

        var rules = _enrichedFor.Should().ContainSingle().Subject;
        rules.Select(r => r.Id).Should().BeEquivalentTo([one.AlertRuleId, two.AlertRuleId]);
        rules.Single(r => r.Id == one.AlertRuleId).ConditionParams.Should().Contain("\"iob\"");
        rules.Single(r => r.Id == two.AlertRuleId).ConditionParams.Should().Contain("\"cob\"").And.Contain("\"threshold\"");
    }

    private const string ExtendWhileTheSensorHasNoValueFor5Minutes = """
        {"snooze":{"smartSnooze":true,"conditions":[
          {"schema_version":2,"type":"sensor_state","sensor_state":{"states":["no_value"],"for_minutes":5}}]}}
        """;

    /// <summary>
    /// While readings with no value arrive, a snooze condition reads that state from its first one, not
    /// the value from before it, however fresh that value is.
    /// </summary>
    [NativeFact]
    public async Task Conditions_ReadTheNoValueStateWhileValuelessReadingsArrive()
    {
        _readings = [Reading(11, 72), Reading(6, 0), Reading(1, 0)];
        var noValue = Instance(ExtendWhileTheSensorHasNoValueFor5Minutes);
        var glucose = Instance(ExtendWhileAbove65);

        await SweepAsync(noValue, glucose);

        ShouldBeExtended(noValue);
        ShouldBeCleared(glucose);
        var context = _enricherInputs.Should().ContainSingle().Subject;
        context.LatestValue.Should().BeNull();
        context.LatestTimestamp.Should().Be(Now.AddMinutes(-1));
        context.LastReadingAt.Should().Be(Now.AddMinutes(-11));
        context.SensorState.Should().Be(new SensorStateSnapshot(SensorState.NoValue, Now.AddMinutes(-6)));
    }

    private const string ExtendWhileTheLowestOf15MinutesIsBelow70 = """
        {"snooze":{"smartSnooze":true,"conditions":[
          {"schema_version":2,"type":"glucose_extreme","glucose_extreme":{"of":"min","operator":"<","value":70,"window_minutes":15}}]}}
        """;

    /// <summary>
    /// The snooze context names its fresh reading, so a windowed condition reads that reading's
    /// recent readings rather than none, which it would read as unknown and clear the snooze on.
    /// </summary>
    [NativeFact]
    public async Task AWindowedCondition_ReadsTheRecentReadingsOfTheFreshReading()
    {
        _readings = [Reading(12, 64), Reading(7, 72), Reading(2, 75)];
        var instance = Instance(ExtendWhileTheLowestOf15MinutesIsBelow70);

        await SweepAsync(instance);

        ShouldBeExtended(instance);
        _enricherInputs.Should().ContainSingle().Which.LatestSource.Should().Be(ReadingSource.Of(_readings[2]));
    }

    [NativeFact]
    public async Task Conditions_SeeTheRateDerivedFromThePreviousReading()
    {
        _readings = [Reading(7, 82), Reading(2, 72)];
        var instance = Instance(ExtendWhileAbove65);

        await SweepAsync(instance);

        var context = _enricherInputs.Should().ContainSingle().Subject;
        context.TrendRate.Should().Be(-2m);
        context.TrendBucket.Should().Be(TrendBucket.Falling);
    }

    [NativeFact]
    public async Task The_snooze_and_wall_clock_contexts_share_one_previous_reading_read()
    {
        _readings = [Reading(7, 82), Reading(2, 72)];
        _repository
            .Setup(r => r.ReadEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnabledAlertRules([
                new AlertRuleSnapshot(Guid.NewGuid(), Tenant, "Signal loss", AlertConditionType.SignalLoss,
                    """{"schema_version": 2, "timeout_minutes": 15}""", AlertRuleSeverity.Warning, "{}", 0, false, null),
            ], []));
        SensorContext? wallClock = null;
        _orchestrator
            .Setup(o => o.EvaluateRulesAsync(
                It.IsAny<IReadOnlyList<AlertRuleSnapshot>>(), It.IsAny<IReadOnlySet<Guid>>(),
                It.IsAny<SensorContext>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<AlertRuleSnapshot>, IReadOnlySet<Guid>, SensorContext, long, bool, CancellationToken>(
                (_, _, context, _, _, _) => wallClock = context)
            .ReturnsAsync(AlertPassOutcome.Decided);

        await SweepAsync(Instance(ExtendWhileAbove65));

        _enricherInputs.Should().ContainSingle().Which.TrendRate.Should().Be(-2m);
        wallClock!.TrendRate.Should().Be(-2m);
        _canonical.Verify(
            c => c.GetStreamPredecessorAsync(It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [NativeFact]
    public async Task ThresholdCondition_FalseForTheFreshValue_ClearsTheSnooze()
    {
        _readings = [Reading(2, 60)];
        var instance = Instance(ExtendWhileAbove65);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task ThresholdCondition_OnAStaleReading_ReadsNoValueAndClears()
    {
        _readings = [Reading(20, 90, trendRate: 2)];
        var instance = Instance(ExtendWhileAbove65);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
        var context = _enricherInputs.Should().ContainSingle().Subject;
        context.LatestValue.Should().BeNull();
        context.TrendRate.Should().BeNull();
    }

    [NativeFact]
    public async Task ThresholdCondition_UsesTheNewestReading()
    {
        _readings = [Reading(7, 50), Reading(2, 72), Reading(12, 40)];
        var instance = Instance(ExtendWhileAbove65);

        await SweepAsync(instance);

        ShouldBeExtended(instance);
    }

    [NativeFact]
    public async Task ConfiguredConditions_TakePrecedenceOverTheTrendFallback()
    {
        // A genuine rise that the trend fallback would accept, but the user's predicate fails.
        FiveMinuteReadings(40, 50, 60);
        var instance = Instance(ExtendWhileAbove65);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task PredictedCondition_IsUnaffectedByTheGlucoseValue()
    {
        // Predictions are enriched independently of LatestValue; with none available the leaf is
        // false whatever the reading says.
        _readings = [Reading(2, 72)];
        var instance = Instance("""
            {"snooze":{"smartSnooze":true,"conditions":[
              {"schema_version":2,"type":"predicted","predicted":{"operator":">","value":70,"within_minutes":30}}]}}
            """);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
    }

    [NativeFact]
    public async Task SignalLossCondition_CountsErrorReadingsAsNoSignal()
    {
        _readings = [Reading(1, 0), Reading(6, 0), Reading(13, 90)];
        var instance = Instance("""
            {"snooze":{"smartSnooze":true,"conditions":[
              {"schema_version":2,"type":"signal_loss","signal_loss":{"timeout_minutes":10}}]}}
            """);

        await SweepAsync(instance);

        ShouldBeExtended(instance);
        var context = _enricherInputs.Should().ContainSingle().Subject;
        context.LastReadingAt.Should().Be(Now.AddMinutes(-13));
        context.LatestValue.Should().BeNull("the last usable reading is older than a snooze reads glucose from");
    }

    [NativeFact]
    public async Task ThresholdCondition_DoesNotReadTheValueBehindAnErrorReading()
    {
        _readings = [Reading(1, 0), Reading(4, 72)];
        var instance = Instance(ExtendWhileAbove65);

        await SweepAsync(instance);

        ShouldBeCleared(instance);
        _enricherInputs.Should().ContainSingle().Which.LatestValue.Should().BeNull();
    }

    [NativeFact]
    public async Task ThresholdCondition_ReadsTheNewestValue_NotOneDatedAhead()
    {
        _readings = [Reading(4, 72), Reading(-60, 300)];
        var instance = Instance(ExtendWhileAbove65);

        await SweepAsync(instance);

        ShouldBeExtended(instance);
        _enricherInputs.Should().ContainSingle().Which.LatestValue.Should().Be(72m);
    }

    // ---- robustness ----

    [NativeFact]
    public async Task MalformedConfigOnOneRule_DoesNotStopTheOthers()
    {
        FiveMinuteReadings(50, 60, 75);
        var malformed = Instance("""{"snooze":{"smartSnooze":true,"maxCount":"lots"}}""");
        var healthy = Instance(SmartOn);

        await SweepAsync(malformed, healthy);

        ShouldBeExtended(malformed);
        ShouldBeExtended(healthy);
    }

    /// <summary>The engine refuses a tracker whose count is below zero.</summary>
    [NativeFact]
    public async Task ASnoozeTheEngineRefuses_IsLeftLapsed_AndDoesNotStopTheOthers()
    {
        FiveMinuteReadings(58, 60, 65);
        var refused = Instance(SmartOn, snoozeCount: -1);
        var next = Instance(SmartOn);

        await SweepAsync(refused, next);

        _updates.Should().NotContain(u => u.Id == refused.InstanceId);
        _resumed.Should().NotContain(r => r.InstanceId == refused.InstanceId, "nothing decided that it ended");
        ShouldBeExtended(next);
    }

    [NativeFact]
    public async Task Resume_runs_in_the_tenants_system_attributed_scope()
    {
        var instance = Instance("""{"snooze":{"smartSnooze":false}}""");

        await SweepAsync(instance);

        _resumed.Should().ContainSingle().Which.Should().Be(
            (instance.InstanceId, Tenant, "job:alert-sweep"));
    }

    [NativeFact]
    public async Task FailingResume_DoesNotStopTheRestOfTheTenant()
    {
        var failing = Instance("""{"snooze":{"smartSnooze":false}}""");
        var next = Instance("""{"snooze":{"smartSnooze":false}}""");
        _resumeThrowsFor = id => id == failing.InstanceId;

        await SweepAsync(failing, next);

        _updates.Should().NotContain(u => u.Id == failing.InstanceId, "a resume that fails leaves the snooze lapsed for the next run");
        ShouldBeCleared(next);
    }

    /// <summary>
    /// The rise is judged on the primary CGM alone while it sends: another CGM's lower readings between its own would
    /// read as a fall.
    /// </summary>
    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LowSnooze_ARiseOfThePrimaryCgm_IsNotHiddenByAnother(bool named)
    {
        var (dexcom, libre) = (Guid.NewGuid(), Guid.NewGuid());
        FiveMinuteReadings(58, 60, 65, ageMinutes: 2);
        _readings.ForEach(r => r.PatientDeviceId = dexcom);
        var primary = _readings[^1];
        SensorGlucose[] others = [Reading(6, 64), Reading(1, 50, trendRate: -3)];
        foreach (var other in others)
            other.PatientDeviceId = libre;
        _readings.AddRange(others);
        if (named)
            _canonical.Setup(c => c.GetPrimaryAsync(Now, It.IsAny<CancellationToken>())).ReturnsAsync(primary);
        var instance = Instance(SmartOn);

        await SweepAsync(instance);

        if (named) ShouldBeExtended(instance);
        else ShouldBeCleared(instance);
    }

    /// <summary>Another app's copies can be the ones shown, so every reading of the primary CGM's own is hidden.</summary>
    [NativeFact]
    public async Task LowSnooze_ARiseOfAPrimaryCgmWhoseCopiesAreHidden_IsExtended()
    {
        FiveMinuteReadings(58, 60, 65, ageMinutes: 3);
        var hidden = _readings;
        hidden.ForEach(r => r.PatientDeviceId = Tenant);
        var newest = hidden[^1];
        _canonical.Setup(c => c.GetPrimaryAsync(Now, It.IsAny<CancellationToken>())).ReturnsAsync(newest);
        _canonical.Setup(c => c.GetStreamSeriesAsync(newest, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. hidden.Select(r => (r, (Guid?)null))]);
        _readings = [Reading(1, 50)];
        var instance = Instance(SmartOn);

        await SweepAsync(instance);

        ShouldBeExtended(instance);
    }
}
