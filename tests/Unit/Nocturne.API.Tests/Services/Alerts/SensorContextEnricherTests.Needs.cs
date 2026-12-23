using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// What <see cref="RuleDataNeeds"/> declares for each condition kind is all the kind reads. The needs of
/// a rule are measured: a flag is needed when the engine's answer on the enricher's context changes with
/// that flag alone left out.
/// </summary>
public partial class SensorContextEnricherTests
{
    private const string ProbeTracker = "00000000-0000-0000-0000-0000000000a1";
    private const string ProbeAlert = "00000000-0000-0000-0000-0000000000a2";
    private const string ProbeState = "Night";

    /// <summary>The flags whose fetches fill each fact.</summary>
    private static readonly Dictionary<string, string[]> FlagsThatFill = new()
    {
        [ContextFactWrites.Glucose] = [nameof(DataNeedsSet.NeedsGlucoseBucket)],
        [ContextFactWrites.Predictions] = [nameof(DataNeedsSet.NeedsPredicted)],
        [ContextFactWrites.Insulin] =
            [nameof(DataNeedsSet.NeedsIob), nameof(DataNeedsSet.NeedsTreatments), nameof(DataNeedsSet.NeedsTempBasal)],
        [ContextFactWrites.Carbs] = [nameof(DataNeedsSet.NeedsCob), nameof(DataNeedsSet.NeedsTreatments)],
        [ContextFactWrites.Pump] = [nameof(DataNeedsSet.NeedsReservoir), nameof(DataNeedsSet.NeedsPumpStatus)],
        [ContextFactWrites.Aps] =
        [
            nameof(DataNeedsSet.NeedsLastApsCycle), nameof(DataNeedsSet.NeedsLastApsEnacted),
            nameof(DataNeedsSet.NeedsSensitivityRatio),
        ],
        [ContextFactWrites.Uploader] = [nameof(DataNeedsSet.NeedsUploaderStatus)],
        [ContextFactWrites.Transmitter] = [nameof(DataNeedsSet.NeedsTransmitterStatus)],
        [ContextFactWrites.StateSpans] =
        [
            nameof(DataNeedsSet.NeedsOverride), nameof(DataNeedsSet.NeedsPumpStatus),
            nameof(DataNeedsSet.NeedsPumpModes), nameof(DataNeedsSet.ReferencedStateSpans),
        ],
        [ContextFactWrites.DeviceAges] = [nameof(DataNeedsSet.NeedsSiteAge), nameof(DataNeedsSet.NeedsSensorAge)],
        [ContextFactWrites.Trackers] = [nameof(DataNeedsSet.ReferencedTrackerDefinitions)],
        [ContextFactWrites.Sleep] = [nameof(DataNeedsSet.NeedsSleepSession)],
        [ContextFactWrites.ActiveAlerts] = [nameof(DataNeedsSet.NeedsActiveAlerts)],
        [ContextFactWrites.DoNotDisturb] = [],
        [ContextFactWrites.TimeZone] = [nameof(DataNeedsSet.NeedsTenantTimeZone)],
        [ContextFactWrites.SensorState] = [nameof(DataNeedsSet.NeedsSensorState)],
        [ContextFactWrites.ApsDetermination] = [nameof(DataNeedsSet.NeedsApsDetermination)],
        [ContextFactWrites.TargetRange] = [nameof(DataNeedsSet.NeedsTargetRange)],
        [ContextFactWrites.GlucoseSeries] = [nameof(DataNeedsSet.NeedsGlucoseSeries)],
        [ContextFactWrites.Fluid] = [nameof(DataNeedsSet.NeedsFluid)],
    };

    /// <summary>The facts a rule may read with no flag of its own, and why.</summary>
    private static readonly Dictionary<string, string> AlwaysInTheContext = new()
    {
        [ContextFactWrites.Glucose] = "the base context carries the newest reading; only its bucket is fetched",
        [ContextFactWrites.DoNotDisturb] = "read on every pass, since suppression applies to every rule",
    };

    /// <summary>
    /// The flags declared beside a fact's own though the engine does not name their fact: a target is the
    /// schedule entry at the tenant's local time.
    /// </summary>
    private static readonly Dictionary<string, string> DeclaredBeside = new()
    {
        [ContextFactWrites.TargetRange] = nameof(DataNeedsSet.NeedsTenantTimeZone),
    };

    private static readonly PropertyInfo[] Flags =
        typeof(DataNeedsSet).GetProperties(BindingFlags.Public | BindingFlags.Instance);

    /// <summary>The categories a condition can name: the engine refuses PumpMode, whose modes pump_state reads.</summary>
    private static IEnumerable<StateSpanCategory> SpanCategories =>
        Enum.GetValues<StateSpanCategory>().Where(category => category != StateSpanCategory.PumpMode);

    /// <summary>One rule per kind, true over <see cref="EveryStoreHoldsData"/>, and one per operand that selects what is fetched.</summary>
    private static List<(AlertConditionType Kind, string Operands)> LiteralProbes =>
    [
        (AlertConditionType.Threshold, """ "operator":"<","value":70 """),
        (AlertConditionType.RateOfChange, """ "operator":"<=","value":-2 """),
        (AlertConditionType.SignalLoss, """ "timeout_minutes":5 """),
        (AlertConditionType.Staleness, """ "operator":">","minutes":5 """),
        (AlertConditionType.Predicted, """ "operator":"<","value":55,"within_minutes":30 """),
        (AlertConditionType.Predicted, """ "operator":"<","value":55,"within_minutes":30,"min_of":["iob","cob"] """),
        (AlertConditionType.Trend, """ "bucket":"falling_fast" """),
        (AlertConditionType.TimeOfDay, """ "from":"00:30","to":"02:00" """),
        (AlertConditionType.Iob, """ "operator":">","value":2 """),
        (AlertConditionType.Cob, """ "operator":">","value":2 """),
        (AlertConditionType.Reservoir, """ "operator":"<","value":20 """),
        (AlertConditionType.SiteAge, """ "operator":">","minutes":4320 """),
        (AlertConditionType.SensorAge, """ "operator":">","minutes":14400 """),
        (AlertConditionType.AlertState, $""" "alert_id":"{ProbeAlert}","state":"firing" """),
        (AlertConditionType.LoopStale, """ "operator":">","minutes":15 """),
        (AlertConditionType.LoopEnactionStale, """ "operator":">","minutes":15 """),
        (AlertConditionType.PumpSuspended, """ "is_active":true """),
        (AlertConditionType.PumpBattery, """ "operator":"<","value":80 """),
        (AlertConditionType.TempBasal, """ "metric":"rate","operator":">","value":1 """),
        (AlertConditionType.UploaderBattery, """ "operator":"<","value":20 """),
        (AlertConditionType.TransmitterBattery, """ "metric":"voltage_a","operator":"<","value":290 """),
        (AlertConditionType.OverrideActive, """ "is_active":true """),
        (AlertConditionType.SensitivityRatio, """ "operator":">","value":1 """),
        (AlertConditionType.DoNotDisturb, """ "is_active":true """),
        (AlertConditionType.GlucoseBucket, """ "buckets":["low"] """),
        (AlertConditionType.TimeSinceLastCarb, """ "operator":"<","minutes":60 """),
        (AlertConditionType.TimeSinceLastBolus, """ "operator":"<","minutes":60 """),
        (AlertConditionType.TimeSinceLastFluid, """ "operator":"<","minutes":60 """),
        (AlertConditionType.DayOfWeek, """ "days":["monday"] """),
        (AlertConditionType.PumpState, """ "mode":"Suspended","is_active":true """),
        (AlertConditionType.StateSpanActive, $""" "category":"Profile","state":"{ProbeState}","is_active":true """),
        (AlertConditionType.StateSpanActive, $""" "category":"Exercise","state":"{ProbeState}","is_active":true """),
        (AlertConditionType.SleepSessionActive, """ "is_active":true """),
        (AlertConditionType.TrackerAge, $""" "tracker_definition_id":"{ProbeTracker}","operator":">","minutes":15 """),
        (AlertConditionType.SensorState, """ "states":["warming_up"] """),
        (AlertConditionType.EventualGlucose, """ "operator":"<","value":70 """),
        (AlertConditionType.CarbsRequired, """ "operator":">","value":10 """),
        (AlertConditionType.GlucoseChange, """ "operator":"<=","value":-30,"window_minutes":15 """),
        (AlertConditionType.GlucoseCount,
            """ "reading":{"operator":"<","value":100},"window_minutes":15,"count":{"operator":">=","value":2} """),
        (AlertConditionType.GlucoseExtreme, """ "of":"max","operator":">","value":115,"window_minutes":15 """),
        .. SpanCategories.Select(category => (AlertConditionType.StateSpanActive, $""" "category":"{category}","is_active":true """)),
    ];

    /// <summary>The kinds whose limit can name a fact, with each fact it can name.</summary>
    private static List<(AlertConditionType Kind, AlertLimitFact Fact)> Limits =>
    [
        .. from kind in new[] { AlertConditionType.Threshold, AlertConditionType.Predicted, AlertConditionType.EventualGlucose }
           from fact in Enum.GetValues<AlertLimitFact>()
           where kind != AlertConditionType.Threshold || fact != AlertLimitFact.LatestGlucose
           select (kind, fact),
    ];

    private static string FactName(AlertLimitFact fact) => JsonSerializer.Serialize(fact).Trim('"');

    public static TheoryData<AlertConditionType, string> Probes
    {
        get
        {
            var probes = new TheoryData<AlertConditionType, string>();
            foreach (var (kind, operands) in LiteralProbes)
                probes.Add(kind, Body(operands));
            foreach (var (kind, fact) in Limits)
            {
                var horizon = kind == AlertConditionType.Predicted ? "\"within_minutes\":30," : "";
                probes.Add(kind, Body($"{horizon}\"operator\":\"<\",\"value_from\":{{\"fact\":\"{FactName(fact)}\"}}"));
            }
            return probes;
        }
    }

    private static string Body(string operands) => $"{{\"schema_version\":2,{operands.Trim()}}}";

    [NativeTheory]
    [MemberData(nameof(Probes))]
    public async Task A_condition_declares_every_need_it_has_and_no_other(AlertConditionType kind, string body)
    {
        EveryStoreHoldsData();
        var enricher = BuildEnricher();
        var rule = MakeRule(kind, body);
        var declared = RuleDataNeeds.Walk([rule]);
        var reads = RuleTrees.Reads(rule);
        var everything = Everything();
        var measured = new HashSet<string>();
        var answers = new List<(Answer Full, Answer Declared)>();

        // A judged glucose leaf needs the sensor's state only while a source reports one that is not ok.
        foreach (var reported in new SensorState?[] { null, SensorState.WarmingUp })
        {
            NewestIs(CareLink, Newest(4, reported));
            var full = await AnswerAsync(enricher, rule, everything);
            foreach (var flag in Flags)
            {
                if (await AnswerAsync(enricher, rule, Without(everything, flag)) != full)
                    measured.Add(flag.Name);
            }
            answers.Add((full, await AnswerAsync(enricher, rule, declared)));
        }

        answers.Should().Contain(answer => answer.Full.Met,
            "the {0} rule must be true over the stores, or leaving a flag out shows nothing", kind);
        measured.Should().BeSubsetOf(reads.SelectMany(fact => FlagsThatFill[fact]),
            "a flag that changes the answer of {0} must fill a fact the engine says it reads", kind);

        var needed = measured
            .Concat(reads.Where(fact => !AlwaysInTheContext.ContainsKey(fact) && FlagsThatFill[fact].Length == 1)
                .Select(fact => FlagsThatFill[fact][0]))
            .Concat(reads.Where(DeclaredBeside.ContainsKey).Select(fact => DeclaredBeside[fact]))
            .ToHashSet();
        var set = Flags.Where(flag => IsSet(declared, flag)).Select(flag => flag.Name).ToList();
        needed.Except(set).Should().BeEmpty(
            "RuleDataNeeds must declare each of these flags for {0}, or its data is never fetched", kind);
        set.Except(needed).Should().BeEmpty(
            "{0} reads nothing these flags fetch: list one that must stay, with its reason, in DeclaredBeside", kind);
        reads.Where(fact => !AlwaysInTheContext.ContainsKey(fact) && !FlagsThatFill[fact].Any(needed.Contains))
            .Should().BeEmpty("{0} reads these facts, so a flag that fills each must be needed", kind);
        answers.Should().OnlyContain(answer => answer.Declared == answer.Full,
            "what a {0} condition declares must give the answer that every fetch gives", kind);
    }

    [NativeFact]
    public void Every_fact_flag_and_kind_is_measured()
    {
        var rules = Probes.Select(row => MakeRule((AlertConditionType)row[0], (string)row[1])).ToList();
        var flags = Flags.Select(flag => flag.Name).ToList();

        FlagsThatFill.Keys.Should().BeEquivalentTo(ContextFactWrites.Facts.Keys, "each fact names the flags that fill it");
        FlagsThatFill.Values.SelectMany(f => f).Distinct().Should().BeEquivalentTo(flags, "each flag fills a fact");
        FlagsThatFill.Where(f => f.Value.Length == 0).Select(f => f.Key)
            .Should().BeSubsetOf(AlwaysInTheContext.Keys, "a fact with no flag is always in the context");

        Flags.Where(flag => !IsSet(Everything(), flag)).Select(flag => flag.Name).Should().BeEmpty("a probe leaves each flag out in turn");
        var declared = RuleDataNeeds.Walk(rules);
        Flags.Where(flag => !IsSet(declared, flag)).Select(flag => flag.Name).Should().BeEmpty("some probe needs each flag");
        rules.SelectMany(rule => RuleTrees.Reads(rule)).Distinct().Should().BeEquivalentTo(ContextFactWrites.Facts.Keys, "some probe reads each fact");

        Enum.GetValues<AlertConditionType>()
            .Where(kind => RuleTrees.Reads(MakeRule(kind, "{}")).Count > 0)
            .Should().BeEquivalentTo(rules.Select(rule => rule.ConditionType).Distinct(),
                "every kind that reads a fact has a probe; the others are nodes whose leaves declare their own needs");
    }

    [NativeFact]
    public void Every_limit_the_engine_takes_from_a_fact_is_measured()
    {
        var accepted = new HashSet<(AlertConditionType, AlertLimitFact)>();
        foreach (var (kind, operands) in LiteralProbes)
        {
            foreach (var fact in Enum.GetValues<AlertLimitFact>())
            {
                var body = JsonNode.Parse(Body(operands))!.AsObject();
                if (!body.Remove("value"))
                    continue;
                body["value_from"] = new JsonObject { ["fact"] = FactName(fact) };
                if (RuleTrees.Leaves(kind, body.ToJsonString()).Count > 0)
                    accepted.Add((kind, fact));
            }
        }

        accepted.Should().BeEquivalentTo(Limits);
    }

    private sealed record Answer(bool Met, bool Unknown, string UnknownFacts);

    private async Task<Answer> AnswerAsync(SensorContextEnricher enricher, AlertRuleSnapshot rule, DataNeedsSet needs)
    {
        var context = await enricher.EnrichForAsync(ProbeContext(), needs, CancellationToken.None);
        var evaluation = await EvaluatedAsync(rule, context);
        return new Answer(evaluation.ConditionMet, evaluation.ConditionUnknown, string.Join(',', evaluation.UnknownFacts));
    }

    private SensorContext ProbeContext() => new()
    {
        LatestValue = 60m,
        LatestTimestamp = Now.AddMinutes(-10),
        LastReadingAt = Now.AddMinutes(-10),
        TrendRate = -3m,
        TrendBucket = TrendBucket.FallingFast,
        LatestSource = CareLink with { ReadingId = NewestId },
    };

    private static bool IsSet(DataNeedsSet needs, PropertyInfo flag) => flag.GetValue(needs) switch
    {
        bool on => on,
        IEnumerable selection => selection.Cast<object>().Any(),
        _ => false,
    };

    private static DataNeedsSet Without(DataNeedsSet needs, PropertyInfo flag)
    {
        var rest = needs with { };
        flag.SetValue(rest, flag.GetValue(DataNeedsSet.None));
        return rest;
    }

    private static DataNeedsSet Everything()
    {
        var all = DataNeedsSet.None with
        {
            ReferencedStateSpans = SpanCategories
                .SelectMany(category => new (StateSpanCategory, string?)[] { (category, null), (category, ProbeState) })
                .ToHashSet(),
            ReferencedTrackerDefinitions = new HashSet<Guid> { Guid.Parse(ProbeTracker) },
        };
        foreach (var flag in Flags.Where(flag => flag.PropertyType == typeof(bool)))
            flag.SetValue(all, true);
        return all;
    }

    /// <summary>
    /// Every store the enricher reads holds data that makes each probe true. It is Sunday 12:00 in UTC and
    /// Monday 01:00 in the tenant's zone.
    /// </summary>
    private void EveryStoreHoldsData()
    {
        var halfHourAgo = Now.AddMinutes(-30);

        _iobCalculator.Setup(s => s.CalculateTotalAsync(It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 3 });
        _cobCalculator.Setup(s => s.CalculateTotalAsync(It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult { Cob = 20 });
        _treatmentService.Setup(s => s.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Treatment { Mills = halfHourAgo.ToMills(), Carbs = 20, Insulin = 2 } });
        FluidRecordsAre((30, 250m));
        _tempBasalRepository.Setup(r => r.GetActiveAtAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TempBasal { StartTimestamp = halfHourAgo, EndTimestamp = Now.AddMinutes(30), Rate = 2, ScheduledRate = 1 });

        _predictionService.Setup(p => p.GetPredictionsAsync(It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlucosePredictionResponse
            {
                IntervalMinutes = 5,
                Predictions = new PredictionCurves { Default = [50, 50, 50], IobOnly = [50, 50, 50], Cob = [50, 50, 50] },
            });
        StreamSeriesHolds(
            Glucose(Now.AddMinutes(-35), 140, CareLink),
            Glucose(Now.AddMinutes(-30), 130, CareLink),
            Glucose(Now.AddMinutes(-25), 120, CareLink),
            Glucose(Now.AddMinutes(-20), 110, CareLink),
            Glucose(Now.AddMinutes(-15), 90, CareLink),
            Glucose(Now.AddMinutes(-10), 60, CareLink));
        ScheduleWithMorningTarget();
        _therapySettingsResolver.Setup(s => s.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Pacific/Auckland");

        _apsSnapshotRepository.Setup(r => r.GetLatestTimestampAsOfAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(halfHourAgo);
        _apsSnapshotRepository.Setup(r => r.GetLatestEnactedTimestampAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(halfHourAgo);
        _apsSnapshotRepository.Setup(r => r.GetLatestSensitivityRatioAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(1.2m);
        var determination = Snapshot(AidAlgorithm.AndroidAps);
        determination.EventualBg = 50;
        determination.SuggestedJson = """{"timestamp":"2026-03-22T11:58:00Z","eventualBG":50,"carbsReq":20}""";
        NewestSnapshotIs(determination);

        PumpIsFresh();
        _reservoirEstimator.Setup(e => e.GetEstimateAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReservoirEstimate(10m, IsLowerBound: false, IsEstimated: false, IsUpperBound: false, Floor: null));
        _uploaderSnapshotRepository.Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UploaderSnapshot { Timestamp = Now.AddMinutes(-2), Battery = 15 });
        _uploaderSnapshotRepository
            .Setup(r => r.GetLatestOfTypeAsync(TransmitterStatus.UploaderType, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UploaderSnapshot
            {
                Timestamp = Now.AddDays(-1),
                Type = TransmitterStatus.UploaderType,
                AdditionalProperties = new() { ["voltagea"] = JsonSerializer.SerializeToElement(280) },
            });
        _deviceEventRepository.Setup(r => r.GetLatestOfAnyTypeAsync(
                It.IsAny<IReadOnlyCollection<DeviceEventType>>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceEvent { Timestamp = Now.AddDays(-4), EventType = DeviceEventType.SiteChange });
        _deviceEventRepository.Setup(r => r.GetLatestByEventTypeAsync(
                DeviceEventType.SensorStart, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceEvent { Timestamp = Now.AddDays(-12), EventType = DeviceEventType.SensorStart });

        SpansStored(
        [
            PumpSpan(nameof(PumpModeState.Suspended), halfHourAgo),
            .. SpanCategories.Select(category => new StateSpan { Category = category, State = ProbeState, StartTimestamp = halfHourAgo }),
        ]);
        _profileActivations.Setup(r => r.GetAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProfileActivation(
                new ProfileActivation { Id = Guid.NewGuid(), StartTimestamp = halfHourAgo, BaseProfileName = ProbeState },
                ProbeState, ProfileScheduleSource.ProfileStore, null, null));
        _sleepService.Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SleepSession() });
        _trackerRepository.Setup(r => r.GetActiveTrackerReferencesAsync(
                It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlySet<Guid> ids, DateTime _, CancellationToken _) =>
                ids.ToDictionary(id => id, _ => new ActiveTrackerReference(halfHourAgo, RecordedAt: null)));
        _alertRepository.Setup(r => r.GetActiveAlertSnapshotsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, ActiveAlertSnapshot>
            {
                [Guid.Parse(ProbeAlert)] = new("firing", halfHourAgo, AcknowledgedAt: null),
            });
        _dndWindows.Setup(r => r.GetUnexpiredSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DndWindowSnapshot>
            {
                new(DndScope.All, StartedAt: halfHourAgo, EndsAt: null, ClearedAt: null, CreatedAt: halfHourAgo),
            });
    }
}
