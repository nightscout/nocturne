using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class AlertSupersessionCheckTests
{
    private static readonly Guid Tenant = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly DateTime Now = new(2026, 9, 23, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime SilencedSince = Now.AddMinutes(-10);

    private static readonly Guid Higher = Guid.NewGuid();
    private static readonly Guid Middle = Guid.NewGuid();
    private static readonly Guid Lower = Guid.NewGuid();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));
    private readonly Mock<IAlertRepository> _repository = new();
    private readonly Mock<IAlertRuleRepository> _rules = new();
    private readonly Mock<IAlertDeliveryService> _delivery = new();
    private readonly Mock<ISensorContextEnricher> _enricher = new();
    private readonly Mock<ICanonicalGlucoseService> _canonical = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly Mock<IEngineAlarmRelay> _alarmRelay = new();
    private readonly Mock<IExcursionResolutionHandler> _resolution = new();

    public AlertSupersessionCheckTests()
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
            .Setup(r => r.SilenceExcursionAsync(It.IsAny<Guid>(), It.IsAny<ExcursionSilence>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _repository
            .Setup(r => r.EndSilenceAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, DateTime _, DateTime _, DateTime? _, DateTime? renotifyAt, int _, DateTime? _, string? _, CancellationToken _) =>
                renotifyAt is null ? QuietEnd.Ended : QuietEnd.EndedHoldingOpening);
    }

    private AlertSupersessionCheck Check() => new(
        _repository.Object,
        new StoredSupersession(_repository.Object),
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
        _broadcast.Object,
        _alarmRelay.Object,
        SettableTenantAccessor.Resolved(Tenant),
        _time,
        NullLogger<AlertSupersessionCheck>.Instance);

    private void Relation(IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> supersedes, params Guid[] open) =>
        Relation(supersedes, higher: AlertRuleSeverity.Critical, muted: [], open);

    private void Relation(
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> supersedes, AlertRuleSeverity higher, Guid[] muted, Guid[] open) =>
        _repository
            .Setup(r => r.GetSupersessionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertSupersession(
                supersedes,
                new Dictionary<Guid, AlertRuleSeverity>
                {
                    [Higher] = higher,
                    [Middle] = AlertRuleSeverity.Warning,
                    [Lower] = AlertRuleSeverity.Warning,
                },
                open.ToHashSet(),
                muted.ToHashSet()));

    private SupersessionCandidate Candidate(
        DateTime? silencedAt = null,
        bool acknowledged = false,
        DateTime? snoozedUntil = null,
        bool inHysteresis = false,
        bool withInstance = true)
    {
        var candidate = new SupersessionCandidate(
            Guid.NewGuid(), Lower,
            inHysteresis ? Now.AddMinutes(-1) : null,
            acknowledged ? Now.AddMinutes(-5) : null,
            silencedAt,
            withInstance ? Guid.NewGuid() : null,
            snoozedUntil,
            snoozedUntil is null ? 0 : 1);
        _repository
            .Setup(r => r.GetSupersessionCandidatesAsync(It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);
        return candidate;
    }

    private void StoredRule(bool enabled = true, AlertRuleUnreadableValues unreadable = AlertRuleUnreadableValues.None) =>
        _repository
            .Setup(r => r.GetRuleAsync(Lower, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertRuleRecord(
                new AlertRuleSnapshot(
                    Lower, Tenant, "Low", AlertConditionType.Threshold,
                    """{"schema_version":2,"operator":"<","value":70}""",
                    AlertRuleSeverity.Warning, "{}", 0, AutoResolveEnabled: false, AutoResolveParams: null),
                null, enabled, null, null, [], unreadable));

    private void VerifyNoSend() =>
        _delivery.Verify(
            d => d.RenotifyAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()),
            Times.Never);

    [NativeFact]
    public async Task An_alert_whose_higher_rule_is_open_is_silenced_and_its_waiting_sends_withdrawn()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Higher, Lower);
        var alert = Candidate();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.SilenceExcursionAsync(alert.ExcursionId, new ExcursionSilence(Now, Higher), It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.ExpirePendingDeliveriesAsync(
            It.Is<IReadOnlyList<Guid>>(ids => ids.SequenceEqual(new[] { alert.InstanceId!.Value })),
            It.IsAny<CancellationToken>()), Times.Once);
        _alarmRelay.Verify(a => a.ClearIfQuietAsync(
            It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { alert.ExcursionId })),
            It.IsAny<CancellationToken>()), Times.Once);
        _broadcast.Verify(b => b.BroadcastAlertEventAsync("alert_silenced", It.IsAny<object>()), Times.Once);
    }

    [NativeFact]
    public async Task A_higher_rule_silences_through_a_rule_in_between_that_is_not_open()
    {
        Relation(
            new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Middle], [Middle] = [Lower] },
            Higher, Lower);
        var alert = Candidate();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.SilenceExcursionAsync(alert.ExcursionId, new ExcursionSilence(Now, Higher), It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeFact]
    public async Task A_silence_another_run_stored_first_is_not_acted_on_twice()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Higher, Lower);
        Candidate();
        _repository
            .Setup(r => r.SilenceExcursionAsync(It.IsAny<Guid>(), It.IsAny<ExcursionSilence>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.ExpirePendingDeliveriesAsync(It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
        _broadcast.Verify(b => b.BroadcastAlertEventAsync(It.IsAny<string>(), It.IsAny<object>()), Times.Never);
    }

    [NativeFact]
    public async Task A_silent_alert_whose_higher_rule_is_still_open_is_left_as_it_is()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Higher, Lower);
        Candidate(silencedAt: SilencedSince);

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.SilenceExcursionAsync(It.IsAny<Guid>(), It.IsAny<ExcursionSilence>(), It.IsAny<CancellationToken>()), Times.Never);
        _repository.Verify(r => r.EndSilenceAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [NativeFact]
    public async Task A_release_re_notifies_at_once_in_the_write_that_ends_the_silence()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = Candidate(silencedAt: SilencedSince);
        StoredRule();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, Now, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _delivery.Verify(d => d.RenotifyAsync(alert.InstanceId!.Value, It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.SettleTransitionAsync(
            alert.ExcursionId, ExcursionTransitionType.ExcursionOpened, Now, It.IsAny<CancellationToken>()), Times.Once);
        _broadcast.Verify(b => b.BroadcastAlertEventAsync("alert_released", It.IsAny<object>()), Times.Once);
    }

    /// <summary>The close ran before the send, so without another the alert just sent would stay on the devices.</summary>
    [NativeTheory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task An_alert_that_closes_while_its_release_is_sent_is_closed_again_after_the_send(bool closes, int closedAgain)
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = Candidate(silencedAt: SilencedSince);
        StoredRule();
        _repository
            .Setup(r => r.OweCloseIfEndedAsync(alert.ExcursionId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(closes);

        await Check().CheckAsync(CancellationToken.None);

        _resolution.Verify(
            h => h.CloseAgainIfEndedAsync(alert.ExcursionId, Tenant, It.IsAny<CancellationToken>()), Times.Exactly(closedAgain));
    }

    [NativeTheory]
    [InlineData(AlertRuleSeverity.Info, false)]
    [InlineData(AlertRuleSeverity.Warning, true)]
    public async Task A_stored_silence_the_severity_or_Do_Not_Disturb_no_longer_allows_is_released(
        AlertRuleSeverity higher, bool muted)
    {
        Relation(
            new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, higher, muted ? [Higher] : [], [Higher, Lower]);
        var alert = Candidate(silencedAt: SilencedSince);
        StoredRule();

        await Check().CheckAsync(CancellationToken.None);

        _delivery.Verify(d => d.RenotifyAsync(alert.InstanceId!.Value, It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
            It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeFact]
    public async Task A_release_re_notifies_at_the_level_of_the_repeats_so_far_without_counting()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = new SupersessionCandidate(
            Guid.NewGuid(), Lower, null, null, SilencedSince, Guid.NewGuid(), null, 0,
            RenotifyCount: 2, Renotify: """{"interval_minutes":10,"steps":[{"after":2,"level":3}]}""");
        _repository
            .Setup(r => r.GetSupersessionCandidatesAsync(It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([alert]);
        StoredRule();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, Now, 3, Now, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeFact]
    public async Task A_release_under_a_stored_policy_the_engine_refuses_still_re_notifies_without_it()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = new SupersessionCandidate(
            Guid.NewGuid(), Lower, null, null, SilencedSince, Guid.NewGuid(), null, 0,
            RenotifyCount: 2, Renotify: """{"interval_minutes":0}""");
        _repository
            .Setup(r => r.GetSupersessionCandidatesAsync(It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([alert]);
        StoredRule();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, Now, 0, null, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [NativeFact]
    public async Task A_release_another_run_ended_first_sends_nothing()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        Candidate(silencedAt: SilencedSince);
        StoredRule();
        _repository
            .Setup(r => r.EndSilenceAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(QuietEnd.Lost);

        await Check().CheckAsync(CancellationToken.None);

        VerifyNoSend();
    }

    [NativeFact]
    public async Task A_release_of_an_acknowledged_alert_ends_the_silence_without_a_send()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = Candidate(silencedAt: SilencedSince, acknowledged: true);
        StoredRule();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, null, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoSend();
        _broadcast.Verify(b => b.BroadcastAlertEventAsync("alert_released", It.IsAny<object>()), Times.Once);
    }

    [NativeFact]
    public async Task A_release_of_a_snoozed_alert_leaves_the_re_notification_to_the_lapse()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = Candidate(silencedAt: SilencedSince, snoozedUntil: Now.AddMinutes(5));
        StoredRule();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, null, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoSend();
    }

    [NativeFact]
    public async Task A_release_of_an_alert_in_hysteresis_keeps_the_silence_until_it_resumes()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        Candidate(silencedAt: SilencedSince, inHysteresis: true);
        StoredRule();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(
            It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyNoSend();
    }

    [NativeTheory]
    [InlineData(false, AlertRuleUnreadableValues.None)]
    [InlineData(true, AlertRuleUnreadableValues.Severity)]
    public async Task A_release_of_a_rule_that_is_off_or_unreadable_ends_the_silence_without_a_send(
        bool enabled, AlertRuleUnreadableValues unreadable)
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = Candidate(silencedAt: SilencedSince);
        StoredRule(enabled, unreadable);

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, null, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoSend();
        _broadcast.Verify(b => b.BroadcastAlertEventAsync("alert_released", It.IsAny<object>()), Times.Once);
    }

    [NativeFact]
    public async Task A_release_of_a_deleted_rule_ends_the_silence_without_a_send()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>>(), Lower);
        var alert = Candidate(silencedAt: SilencedSince);

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, null, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoSend();
    }

    [NativeFact]
    public async Task A_release_before_the_opening_raised_an_instance_leaves_the_send_to_the_owed_opening()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = Candidate(silencedAt: SilencedSince, withInstance: false);
        StoredRule();

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, null, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoSend();
    }

    [NativeFact]
    public async Task A_release_that_Do_Not_Disturb_covers_ends_the_silence_without_a_send()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Lower);
        var alert = Candidate(silencedAt: SilencedSince);
        StoredRule();
        _enricher
            .Setup(e => e.EnrichAsync(It.IsAny<SensorContext>(), It.IsAny<IEnumerable<AlertRuleSnapshot>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorContext ctx, IEnumerable<AlertRuleSnapshot> _, CancellationToken _) =>
                ctx with { ActiveDndScopes = new HashSet<DndScope> { DndScope.All } });

        await Check().CheckAsync(CancellationToken.None);

        _repository.Verify(r => r.EndSilenceAsync(alert.ExcursionId, SilencedSince, Now, null, null, It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoSend();
    }

    [NativeFact]
    public async Task A_store_that_cannot_be_read_is_left_to_the_next_sweep()
    {
        _repository
            .Setup(r => r.GetSupersessionAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection refused"));

        var act = () => Check().CheckAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    /// <summary>The check runs at the end of an evaluation pass, which has decided every rule by then.</summary>
    [NativeFact]
    public async Task An_alert_the_engine_refuses_is_left_to_the_next_sweep()
    {
        Relation(new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] }, Higher, Lower);
        var refused = Candidate() with { SnoozeCount = -1 };
        _repository
            .Setup(r => r.GetSupersessionCandidatesAsync(It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([refused]);

        var act = () => Check().CheckAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        _repository.Verify(r => r.SilenceExcursionAsync(It.IsAny<Guid>(), It.IsAny<ExcursionSilence>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
