using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Alerts.Corpus;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Alerts;

public partial class SensorContextEnricherTests
{
    private static readonly TimeoutException StoreDown = new("store unavailable");

    private void SpanReadsFail()
    {
        _stateSpanService
            .Setup(s => s.GetActiveAtAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);
        _stateSpanService
            .Setup(s => s.GetStateSpansAsync(
                It.IsAny<StateSpanCategory?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);
        DeviceStatusOverrideReadFails();
        _profileActivations
            .Setup(p => p.GetAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);
        _sleepService
            .Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);
        _pumpSnapshotRepository
            .Setup(p => p.GetLatestAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Timestamp = Now.AddMinutes(-1) });
    }

    private void DeviceStatusOverrideReadFails() =>
        _stateSpanService
            .Setup(s => s.GetAllCopiesAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);

    [NativeTheory]
    [InlineData(AlertConditionType.OverrideActive, "", "state_spans")]
    [InlineData(AlertConditionType.PumpSuspended, "", "state_spans")]
    [InlineData(AlertConditionType.PumpState, "\"mode\":\"Automatic\",", "state_spans")]
    [InlineData(AlertConditionType.StateSpanActive, "\"category\":\"Illness\",", "state_spans")]
    [InlineData(AlertConditionType.StateSpanActive, "\"category\":\"Profile\",\"state\":\"Active\",", "state_spans")]
    [InlineData(AlertConditionType.SleepSessionActive, "", "sleep")]
    public async Task A_failed_read_of_a_span_is_unknown_whichever_way_the_condition_asks(
        AlertConditionType type, string payload, string fact)
    {
        SpanReadsFail();

        foreach (var isActive in new[] { "true", "false" })
        {
            var rule = MakeRule(type, $$"""{"schema_version":2,{{payload}}"is_active":{{isActive}}}""");

            var enriched = await EnrichedAsync(rule);
            var evaluation = await EvaluatedAsync(rule, enriched);

            evaluation.ConditionUnknown.Should().BeTrue("is_active {0}", isActive);
            evaluation.ConditionMet.Should().BeFalse("is_active {0}", isActive);
            evaluation.UnknownFacts.Should().ContainSingle().Which.Fact.Should().Be(fact);
            enriched.HasUnreadFacts.Should().BeTrue("the pass is worth repeating");
        }
    }

    [NativeFact]
    public async Task A_failed_read_leaves_a_rule_that_does_not_read_it_decided()
    {
        SpanReadsFail();
        var asleep = MakeRule(AlertConditionType.SleepSessionActive, """{"schema_version":2,"is_active":true}""");

        var enriched = await BuildEnricher().EnrichAsync(
            BaseContext() with { LatestValue = 60m }, [asleep, LowRule()], CancellationToken.None);

        (await EvaluatedAsync(LowRule(), enriched)).ConditionMet.Should().BeTrue();
    }

    [NativeTheory]
    [InlineData(AlertConditionType.TrackerAge, "\"tracker_definition_id\":\"0b9e5b52-6f0f-4c58-9f0a-3a0f3a0d5a11\",\"operator\":\">=\",\"minutes\":5", "trackers")]
    [InlineData(AlertConditionType.AlertState, "\"alert_id\":\"0b9e5b52-6f0f-4c58-9f0a-3a0f3a0d5a11\",\"state\":\"firing\"", "active_alerts")]
    public async Task A_failed_read_of_the_trackers_or_the_alerts_is_unknown_and_leaves_the_other_rules_decided(
        AlertConditionType type, string payload, string fact)
    {
        _trackerRepository
            .Setup(r => r.GetActiveTrackerReferencesAsync(
                It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);
        _alertRepository.Setup(r => r.GetActiveAlertSnapshotsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(StoreDown);
        var wire = AlertConditionTypeNames.ToWireString(type);
        var plain = MakeRule(type, $$"""{"schema_version":2,{{payload}}}""");
        var negated = MakeRule(
            AlertConditionType.Not, $$$"""{"schema_version":2,"child":{"type":"{{{wire}}}","{{{wire}}}":{ {{{payload}}} } } }""");

        var enriched = await BuildEnricher().EnrichAsync(
            BaseContext() with { LatestValue = 60m }, [plain, negated, LowRule()], CancellationToken.None);

        foreach (var rule in new[] { plain, negated })
        {
            var evaluation = await EvaluatedAsync(rule, enriched);
            evaluation.ConditionUnknown.Should().BeTrue("{0}", rule.ConditionType);
            evaluation.UnknownFacts.Should().ContainSingle().Which.Fact.Should().Be(fact);
        }
        (await EvaluatedAsync(LowRule(), enriched)).ConditionMet.Should().BeTrue();
        enriched.HasUnreadFacts.Should().BeTrue("the pass is worth repeating");
    }

    [Fact]
    public async Task A_completed_read_that_finds_nothing_marks_nothing_unread()
    {
        _stateSpanService
            .Setup(s => s.GetAllCopiesAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var rules = new[]
        {
            MakeRule(AlertConditionType.OverrideActive, """{"schema_version":2,"is_active":true}"""),
            MakeRule(AlertConditionType.PumpState, """{"schema_version":2,"mode":"Automatic","is_active":true}"""),
            MakeRule(AlertConditionType.StateSpanActive, """{"schema_version":2,"category":"Illness","is_active":true}"""),
            MakeRule(AlertConditionType.SleepSessionActive, """{"schema_version":2,"is_active":true}"""),
            MakeRule(AlertConditionType.TrackerAge, """{"schema_version":2,"tracker_definition_id":"0b9e5b52-6f0f-4c58-9f0a-3a0f3a0d5a11","operator":">=","minutes":5}"""),
            MakeRule(AlertConditionType.AlertState, """{"schema_version":2,"alert_id":"0b9e5b52-6f0f-4c58-9f0a-3a0f3a0d5a11","state":"firing"}"""),
        };
        _trackerRepository
            .Setup(r => r.GetActiveTrackerReferencesAsync(
                It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _alertRepository.Setup(r => r.GetActiveAlertSnapshotsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, ActiveAlertSnapshot>());

        var enriched = await BuildEnricher().EnrichAsync(BaseContext(), rules, CancellationToken.None);

        enriched.HasUnreadFacts.Should().BeFalse();
    }

    [Fact]
    public async Task An_override_that_was_read_stands_when_the_read_of_device_status_overrides_fails()
    {
        var started = Now.AddMinutes(-20);
        _stateSpanService
            .Setup(s => s.GetActiveAtAsync(
                StateSpanCategory.Override, It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateSpan { Category = StateSpanCategory.Override, StartTimestamp = started });
        DeviceStatusOverrideReadFails();
        var rule = MakeRule(AlertConditionType.OverrideActive, """{"schema_version":2,"is_active":true}""");

        var enriched = await EnrichedAsync(rule);

        enriched.ActiveOverride.Should().Be(new OverrideSnapshot(started));
        enriched.ActiveOverrideUnknown.Should().BeFalse();
    }

    [Fact]
    public async Task No_override_running_is_unknown_when_the_read_of_device_status_overrides_fails()
    {
        DeviceStatusOverrideReadFails();
        var rule = MakeRule(AlertConditionType.OverrideActive, """{"schema_version":2,"is_active":false}""");

        var enriched = await EnrichedAsync(rule);

        enriched.ActiveOverrideUnknown.Should().BeTrue();
        enriched.OverridesRead.Should().BeNull("nothing was seen to report an anomaly from");
    }

    /// <summary>
    /// The override in effect could not be read, so one a fast uploader clock dates ahead does not say how long
    /// an override has run.
    /// </summary>
    [Fact]
    public async Task An_override_dated_ahead_does_not_stand_in_for_one_whose_read_failed()
    {
        SpanReadsFail();
        _stateSpanService
            .Setup(s => s.GetAllCopiesAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([OverrideSpan(Now.AddMinutes(2), StateSpanMetadataExtensions.DeviceStatusCollection)]);
        var rule = MakeRule(AlertConditionType.OverrideActive, """{"schema_version":2,"is_active":true}""");

        var enriched = await EnrichedAsync(rule);

        enriched.ActiveOverride.Should().BeNull();
        enriched.ActiveOverrideUnknown.Should().BeTrue();
    }

    /// <summary>Its leaf reads the tenant's time zone, so the enricher reads it before Do Not Disturb does.</summary>
    private static AlertRuleSnapshot RuleOnTheTimeOfDay() => MakeRule(
        AlertConditionType.TimeOfDay, """{"schema_version":2,"from":"22:00","to":"06:00","timezone":null}""");

    /// <summary>
    /// The clock reads 12:00 UTC. The schedule is in effect in UTC in the first case and not in the second,
    /// and either is a guess. Delivery is gated by the guess as it always was.
    /// </summary>
    [NativeTheory]
    [InlineData(11, 13, true)]
    [InlineData(22, 7, false)]
    public async Task A_schedule_read_in_a_guessed_zone_leaves_the_condition_unknown_and_the_gate_as_it_was(
        int from, int to, bool gated)
    {
        _alertSettings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantAlertSettingsSnapshot(true, new TimeOnly(from, 0), new TimeOnly(to, 0)));
        _therapySettingsResolver.Setup(s => s.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);

        var zoned = RuleOnTheTimeOfDay();
        foreach (var (isActive, leafReadsZone) in new[] { ("true", false), ("false", false), ("true", true) })
        {
            var rule = MakeRule(AlertConditionType.DoNotDisturb, $$"""{"schema_version":2,"is_active":{{isActive}}}""");

            var enriched = await BuildEnricher().EnrichAsync(
                BaseContext(), leafReadsZone ? [rule, zoned] : [rule], CancellationToken.None);

            (await EvaluatedAsync(rule, enriched)).UnknownFacts.Should().ContainSingle()
                .Which.Fact.Should().Be("do_not_disturb");
            enriched.ActiveDndScopes.Contains(DndScope.All).Should().Be(gated);
        }
    }

    [Fact]
    public async Task A_failed_zone_read_leaves_do_not_disturb_answered_while_its_schedule_is_off()
    {
        _therapySettingsResolver.Setup(s => s.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);
        var zoned = RuleOnTheTimeOfDay();

        (await EnrichedAsync(zoned)).ActiveDoNotDisturbUnknown.Should().BeFalse();
    }

    [Fact]
    public async Task A_manual_window_is_an_answer_whatever_zone_the_schedule_was_read_in()
    {
        var started = Now.AddMinutes(-30);
        _alertSettings.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SydneyEveningSchedule);
        _therapySettingsResolver.Setup(s => s.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(StoreDown);
        _dndWindows.Setup(r => r.GetUnexpiredSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DndWindowSnapshot(DndScope.All, started, null, null, started)]);
        var zoned = RuleOnTheTimeOfDay();

        var enriched = await EnrichedAsync(zoned);

        enriched.ActiveDoNotDisturb!.StartedAt.Should().Be(started);
        enriched.ActiveDoNotDisturbUnknown.Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_that_cancels_a_read_is_not_a_failed_read()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();
        _sleepService
            .Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(source.Token));
        var asleep = MakeRule(AlertConditionType.SleepSessionActive, """{"schema_version":2,"is_active":true}""");

        var act = () => BuildEnricher().EnrichAsync(BaseContext(), [asleep], source.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
