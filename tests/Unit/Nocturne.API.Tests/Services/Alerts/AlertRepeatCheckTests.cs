using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class AlertRepeatCheckTests
{
    private static readonly Guid Tenant = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid Rule = Guid.NewGuid();
    private static readonly Guid BrokenRule = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 9, 23, 3, 0, 0, DateTimeKind.Utc);

    private const string EscalatesAtTheSecondRepeat =
        """{"interval_minutes":15,"steps":[{"after":1,"level":1},{"after":2,"level":2}]}""";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));
    private readonly Mock<IAlertRepository> _repository = new();
    private readonly Mock<IAlertRuleRepository> _rules = new();
    private readonly Mock<IAlertDeliveryService> _delivery = new();
    private readonly Mock<ISensorContextEnricher> _enricher = new();
    private readonly Mock<ICanonicalGlucoseService> _canonical = new();
    private readonly Mock<IExcursionResolutionHandler> _resolution = new();

    public AlertRepeatCheckTests()
    {
        _enricher
            .Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorContext ctx, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) => ctx);
        _canonical
            .Setup(c => c.GetLatestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Timestamp = Now.AddMinutes(-2), Mgdl = 61 });
        _rules
            .Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>());
        _repository
            .Setup(r => r.GetTenantAlertContextAsync(Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantAlertContext(Tenant, "Synthetic", "synthetic", "Synthetic", true, null));
        _repository
            .Setup(r => r.RecordRepeatAsync(
                It.IsAny<RepeatCandidate>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(QuietEnd.EndedHoldingOpening);
        StoredRule();
    }

    private void StoredRule(bool enabled = true, AlertRuleUnreadableValues unreadable = AlertRuleUnreadableValues.None) =>
        _repository
            .Setup(r => r.GetRuleAsync(Rule, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertRuleRecord(
                new AlertRuleSnapshot(
                    Rule, Tenant, "Low", AlertConditionType.Threshold,
                    """{"schema_version":2,"operator":"<","value":70}""",
                    AlertRuleSeverity.Warning, "{}", 0, AutoResolveEnabled: false, AutoResolveParams: null),
                null, enabled, null, null, [], unreadable));

    private AlertRepeatCheck Check() => new(
        _repository.Object,
        Lifecycles.Engine(_time),
        new AlertRenotifier(
            SettableTenantAccessor.Resolved(Tenant),
            _repository.Object,
            _rules.Object,
            _delivery.Object,
            _enricher.Object,
            _canonical.Object,
            _time,
            NullLogger<AlertRenotifier>.Instance),
        _resolution.Object,
        SettableTenantAccessor.Resolved(Tenant),
        _time,
        NullLogger<AlertRepeatCheck>.Instance);

    private RepeatCandidate Candidate(
        DateTime? renotifyFrom,
        DateTime? renotifiedAt = null,
        int count = 0,
        DateTime? snoozedUntil = null,
        bool inHysteresis = false,
        string renotify = EscalatesAtTheSecondRepeat,
        Guid? rule = null)
    {
        var candidate = new RepeatCandidate(
            Guid.NewGuid(), rule ?? Rule, Guid.NewGuid(), renotify, renotifiedAt, renotifyFrom, count,
            inHysteresis ? Now.AddMinutes(-1) : null, snoozedUntil, snoozedUntil is null ? 0 : 1);
        _repository
            .Setup(r => r.GetRepeatCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);
        return candidate;
    }

    private void VerifyNotRecorded() =>
        _repository.Verify(r => r.RecordRepeatAsync(
            It.IsAny<RepeatCandidate>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
            It.IsAny<CancellationToken>()),
            Times.Never);

    private void VerifyNoClockStarted() =>
        _repository.Verify(
            r => r.StartRepeatClockAsync(It.IsAny<RepeatCandidate>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private void VerifyNoSend() =>
        _delivery.Verify(
            d => d.RenotifyAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()),
            Times.Never);

    [NativeFact]
    public async Task A_repeat_due_one_interval_after_the_clock_is_recorded_with_the_engine_clock_then_sent()
    {
        var alert = Candidate(renotifyFrom: Now.AddMinutes(-15));

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.RecordRepeatAsync(alert, 1, 1, Now, Now, It.IsAny<CancellationToken>()), Times.Once);
        _delivery.Verify(d => d.RenotifyAsync(alert.InstanceId, It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.SettleTransitionAsync(
            alert.ExcursionId, ExcursionTransitionType.ExcursionOpened, Now, It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeTheory]
    [InlineData(null, 61, -10)]
    [InlineData(SensorGlucoseQuality.Invalid, null, 0)]
    public async Task A_repeat_carries_the_reading_and_its_time_only_when_it_has_a_usable_value(
        SensorGlucoseQuality? quality, int? sent, int timedAtMinutes)
    {
        _canonical
            .Setup(c => c.GetLatestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Timestamp = Now.AddMinutes(-10), Mgdl = 61, Quality = quality });
        var alert = Candidate(renotifyFrom: Now.AddMinutes(-15));

        await Check().CheckAsync(CancellationToken.None);

        _delivery.Verify(d => d.RenotifyAsync(alert.InstanceId, It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.Is<AlertPayload>(p => p.GlucoseValue == sent && p.ReadingTimestamp == Now.AddMinutes(timedAtMinutes)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeFact]
    public async Task Each_repeat_counts_and_reaches_the_level_of_its_step()
    {
        var alert = Candidate(renotifyFrom: Now.AddMinutes(-15), renotifiedAt: Now.AddMinutes(-15), count: 1);

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.RecordRepeatAsync(alert, 2, 2, Now, Now, It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeFact]
    public async Task A_repeat_not_yet_due_sends_nothing()
    {
        Candidate(renotifyFrom: Now.AddMinutes(-14).AddSeconds(-59));

        await Check().CheckAsync(CancellationToken.None);

        VerifyNotRecorded();
        VerifyNoClockStarted();
        VerifyNoSend();
    }

    [NativeFact]
    public async Task An_alert_with_no_clock_gets_the_clock_the_engine_starts_and_nothing_is_sent()
    {
        var alert = Candidate(renotifyFrom: null);

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.StartRepeatClockAsync(alert, Now, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNotRecorded();
        VerifyNoSend();
    }

    [NativeFact]
    public async Task An_alert_in_hysteresis_or_snoozed_does_not_repeat_or_start_a_clock()
    {
        Candidate(renotifyFrom: null, inHysteresis: true);
        await Check().CheckAsync(CancellationToken.None);

        Candidate(renotifyFrom: Now.AddMinutes(-30), snoozedUntil: Now.AddMinutes(-1));
        await Check().CheckAsync(CancellationToken.None);

        VerifyNotRecorded();
        VerifyNoClockStarted();
    }

    [NativeFact]
    public async Task A_repeat_Do_Not_Disturb_covers_is_not_recorded_so_it_stays_due()
    {
        Candidate(renotifyFrom: Now.AddMinutes(-15));
        _enricher
            .Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorContext ctx, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) =>
                ctx with { ActiveDndScopes = new HashSet<DndScope> { DndScope.All } });

        await Check().CheckAsync(CancellationToken.None);

        VerifyNotRecorded();
        VerifyNoSend();
    }

    /// <summary>A rule this build cannot read has a stand-in severity, so its repeat would be sent as a guess.</summary>
    [NativeTheory]
    [InlineData(false, AlertRuleUnreadableValues.None)]
    [InlineData(true, AlertRuleUnreadableValues.Severity)]
    public async Task An_alert_of_a_rule_that_is_off_or_unreadable_is_not_repeated(
        bool enabled, AlertRuleUnreadableValues unreadable)
    {
        Candidate(renotifyFrom: Now.AddMinutes(-15));
        StoredRule(enabled, unreadable);

        await Check().CheckAsync(CancellationToken.None);

        VerifyNotRecorded();
        VerifyNoSend();
    }

    [NativeFact]
    public async Task A_rule_deleted_since_its_alert_was_read_does_not_stop_the_repeats_of_the_others()
    {
        var gone = Candidate(renotifyFrom: Now.AddMinutes(-15), rule: Guid.NewGuid());
        var sound = Candidate(renotifyFrom: Now.AddMinutes(-15));
        _repository
            .Setup(r => r.GetRepeatCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([gone, sound]);

        await Check().CheckAsync(CancellationToken.None);

        _delivery.Verify(d => d.RenotifyAsync(sound.InstanceId, It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()), Times.Once);
        _delivery.VerifyNoOtherCalls();
    }

    [NativeFact]
    public async Task A_repeat_another_run_recorded_first_sends_nothing()
    {
        Candidate(renotifyFrom: Now.AddMinutes(-15));
        _repository
            .Setup(r => r.RecordRepeatAsync(
                It.IsAny<RepeatCandidate>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(QuietEnd.Lost);

        await Check().CheckAsync(CancellationToken.None);

        VerifyNoSend();
    }

    [NativeFact]
    public async Task A_repeat_of_an_alert_that_ended_while_it_was_sent_owes_its_close_again()
    {
        var alert = Candidate(renotifyFrom: Now.AddMinutes(-15));
        _repository
            .Setup(r => r.OweCloseIfEndedAsync(alert.ExcursionId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Check().CheckAsync(CancellationToken.None);

        _resolution.Verify(h => h.CloseAgainIfEndedAsync(alert.ExcursionId, Tenant, It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeFact]
    public async Task A_stored_policy_that_does_not_read_repeats_nothing()
    {
        Candidate(renotifyFrom: Now.AddMinutes(-60), renotify: "not json");

        await Check().CheckAsync(CancellationToken.None);

        VerifyNotRecorded();
    }

    [NativeFact]
    public async Task A_stored_policy_the_engine_refuses_skips_only_its_alerts()
    {
        var broken = Candidate(renotifyFrom: Now.AddMinutes(-60), renotify: """{"interval_minutes":0}""", rule: BrokenRule);
        var sound = Candidate(renotifyFrom: Now.AddMinutes(-15));
        _repository
            .Setup(r => r.GetRepeatCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([broken, broken with { ExcursionId = Guid.NewGuid() }, sound]);

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.RecordRepeatAsync(sound, 1, 1, Now, Now, It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.RecordRepeatAsync(
            It.Is<RepeatCandidate>(c => c.AlertRuleId == BrokenRule), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(),
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
