using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.TestDoubles;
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

    /// <summary>
    /// What leaves a rule decided when no store can be read: the reading itself, the state of a sensor whose reading
    /// has a value, the guess of a time zone, and the gate on delivery.
    /// </summary>
    private static readonly string[] DecidedWithoutAStore =
        [ContextFactWrites.Glucose, ContextFactWrites.DoNotDisturb, ContextFactWrites.TimeZone, ContextFactWrites.SensorState];

    /// <summary>
    /// Every store a fact is read from fails. The settings and windows of Do Not Disturb do not, since a pass that
    /// cannot read them decides nothing.
    /// </summary>
    private void EveryStoreFails()
    {
        Mock[] stores =
        [
            _iobCalculator, _cobCalculator, _treatmentService, _bolusRepository, _carbIntakeRepository,
            _deviceEventRepository, _pumpSnapshotRepository, _apsSnapshotRepository, _tempBasalRepository, _stateSpans,
            _uploaderSnapshotRepository, _stateSpanService, _alertRepository, _targetRangeScheduleRepository,
            _activeProfileResolver, _therapySettingsRepository, _patientRecords, _profileActivations,
            _therapySettingsResolver, _sleepService, _trackerRepository, _predictionService, _reservoirEstimator,
            _sensorStates, _canonicalGlucose, _fluid,
        ];
        foreach (var store in stores)
        {
            store.Reset();
            store.DefaultValueProvider = new Fails();
        }
    }

    private sealed class Fails : DefaultValueProvider
    {
        protected override object GetDefaultValue(Type type, Mock mock) => throw StoreDown;
    }

    [NativeTheory]
    [MemberData(nameof(Probes))]
    public async Task A_low_is_decided_beside_any_condition_whose_facts_cannot_be_read(AlertConditionType kind, string body)
    {
        EveryStoreFails();
        var rule = MakeRule(kind, body);

        var enriched = await BuildEnricher().EnrichAsync(ProbeContext(), [rule, LowRule()], CancellationToken.None);

        (await EvaluatedAsync(LowRule(), enriched)).ConditionMet.Should().BeTrue();
        if (RuleTrees.Reads(rule).Except(DecidedWithoutAStore).Any()
            || kind is AlertConditionType.GlucoseBucket or AlertConditionType.SensorState)
            (await EvaluatedAsync(rule, enriched)).ConditionUnknown.Should().BeTrue("{0} was not read", kind);
    }

    [NativeFact]
    public async Task A_failed_read_of_a_fact_with_no_mark_of_its_own_is_worth_repeating()
    {
        EveryStoreFails();

        foreach (var kind in new[]
        {
            AlertConditionType.Reservoir, AlertConditionType.SiteAge, AlertConditionType.SensorAge,
            AlertConditionType.AlertState, AlertConditionType.LoopStale, AlertConditionType.LoopEnactionStale,
            AlertConditionType.PumpBattery, AlertConditionType.PumpSuspended, AlertConditionType.UploaderBattery,
            AlertConditionType.TransmitterBattery, AlertConditionType.SensitivityRatio, AlertConditionType.TimeSinceLastCarb,
            AlertConditionType.TimeSinceLastBolus, AlertConditionType.TimeSinceLastFluid, AlertConditionType.TrackerAge,
            AlertConditionType.EventualGlucose, AlertConditionType.GlucoseCount, AlertConditionType.SensorState,
        })
        {
            var rule = MakeRule(kind, (string)Probes.First(p => (AlertConditionType)p[0] == kind)[1]);

            var enriched = await BuildEnricher().EnrichAsync(ProbeContext(), [rule], CancellationToken.None);

            enriched.HasUnreadFacts.Should().BeTrue("{0} was not read", kind);
        }
    }

    /// <summary>A number no body or pump can have is unknown, and reading it again would not change that.</summary>
    [NativeTheory]
    [InlineData(1e300)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    [InlineData(-1e30)]
    public async Task A_stored_number_out_of_all_range_is_unknown_and_a_low_beside_it_is_decided(double stored)
    {
        EveryStoreHoldsData();
        _iobCalculator.Setup(s => s.CalculateTotalAsync(It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = stored });
        _cobCalculator.Setup(s => s.CalculateTotalAsync(It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult { Cob = stored });
        _predictionService.Setup(p => p.GetPredictionsAsync(It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<Nocturne.Core.Models.V4.SensorGlucose?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlucosePredictionResponse
            {
                IntervalMinutes = 5,
                Predictions = new PredictionCurves { Default = [50, stored, 50], IobOnly = [stored], Cob = [50, 50, stored] },
            });
        _apsSnapshotRepository
            .Setup(r => r.GetAsync(null, It.IsAny<DateTime?>(), null, null, 1, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsSnapshot { Timestamp = Now.AddMinutes(-1), EventualBg = stored }]);
        PumpDeliveryStores.HoldTempBasals(
            _tempBasalRepository,
            new TempBasal { StartTimestamp = Now.AddMinutes(-30), EndTimestamp = Now.AddMinutes(30), Rate = stored });

        foreach (var kind in new[]
        {
            AlertConditionType.Iob, AlertConditionType.Cob, AlertConditionType.Predicted,
            AlertConditionType.EventualGlucose, AlertConditionType.TempBasal,
        })
        {
            foreach (var probe in Probes.Where(p => (AlertConditionType)p[0] == kind))
            {
                var rule = MakeRule(kind, (string)probe[1]);

                var enriched = await BuildEnricher().EnrichAsync(ProbeContext(), [rule, LowRule()], CancellationToken.None);

                (await EvaluatedAsync(rule, enriched)).ConditionUnknown.Should().BeTrue("{0} {1}", kind, probe[1]);
                (await EvaluatedAsync(LowRule(), enriched)).ConditionMet.Should().BeTrue("a low beside {0}", kind);
                enriched.HasUnreadFacts.Should().BeFalse("{0} was read", kind);
            }
        }
    }

    [Fact]
    public async Task A_live_pass_reads_no_device_record_dated_past_what_a_wrong_clock_explains()
    {
        var bound = Now + FutureDatedReadings.Margin;
        var rules = Probes.Select(p => MakeRule((AlertConditionType)p[0], (string)p[1])).ToList();
        EveryStoreHoldsData();

        await BuildEnricher().EnrichAsync(ProbeContext(), rules, CancellationToken.None);

        _apsSnapshotRepository.Verify(r => r.GetLatestTimestampAsOfAsync(bound, It.IsAny<CancellationToken>()));
        _apsSnapshotRepository.Verify(r => r.GetLatestEnactedTimestampAsync(bound, It.IsAny<CancellationToken>()));
        _apsSnapshotRepository.Verify(r => r.GetLatestSensitivityRatioAsync(bound, It.IsAny<CancellationToken>()));
        _apsSnapshotRepository.Verify(r => r.GetAsync(null, bound, null, null, 1, 0, true, It.IsAny<CancellationToken>()));
        _pumpSnapshotRepository.Verify(r => r.GetLatestAsync(bound, It.IsAny<CancellationToken>()));
        _uploaderSnapshotRepository.Verify(r => r.GetWeakestBatteryAsync(It.IsAny<DateTime>(), DeviceClockSkew.LatestCredible(Now), It.IsAny<CancellationToken>()));
        _uploaderSnapshotRepository.Verify(
            r => r.GetLatestOfTypeAsync(TransmitterStatus.UploaderType, bound, It.IsAny<CancellationToken>()));
        _deviceEventRepository.Verify(
            r => r.GetLatestOfAnyTypeAsync(It.IsAny<IReadOnlyCollection<DeviceEventType>>(), bound, It.IsAny<CancellationToken>()));
        _deviceEventRepository.Verify(
            r => r.GetLatestByEventTypeAsync(DeviceEventType.SensorStart, bound, It.IsAny<CancellationToken>()));
    }
}
