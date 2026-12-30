using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>
/// Tests for the V4-native <see cref="CobCalculator"/> operating on <see cref="CarbIntake"/>
/// and <see cref="Bolus"/> records. Verifies the decay algorithm
/// via the <see cref="ICobCalculator"/> interface, without legacy absorption adjustments.
/// </summary>
public class CobCalculatorTests
{
    private readonly CobCalculator _calculator;
    private readonly Mock<IApsSnapshotRepository> _apsSnapshotRepo;

    private const double CarbAbsorptionRate = 30.0;
    private const double DefaultSensitivity = 50.0;
    private const double CarbRatio = 18.0;
    private const double DefaultDIA = 3.0;
    private const double DefaultBasalRate = 1.0;

    public CobCalculatorTests()
    {
        var sensitivityResolver = new Mock<ISensitivityResolver>();
        sensitivityResolver
            .Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DefaultSensitivity);

        var carbRatioResolver = new Mock<ICarbRatioResolver>();
        carbRatioResolver
            .Setup(c => c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CarbRatio);

        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings
            .Setup(t => t.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CarbAbsorptionRate);
        therapySettings
            .Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DefaultDIA);

        _apsSnapshotRepo = new Mock<IApsSnapshotRepository>();
        _apsSnapshotRepo
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<ApsSnapshot>());

        // Real IobCalculator — COB calculation calls IOB internally for activity
        var basalSegments = MockBasalSegments.Flat(DefaultBasalRate);

        var iobApsRepo = new Mock<IApsSnapshotRepository>();
        iobApsRepo
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<ApsSnapshot>());

        var pumpRepo = new Mock<IPumpSnapshotRepository>();
        pumpRepo
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<PumpSnapshot>());

        var iobCalculator = new IobCalculator(
            therapySettings.Object,
            sensitivityResolver.Object,
            basalSegments.Object,
            iobApsRepo.Object,
            pumpRepo.Object,
            MockStateSpans.Empty().Object
        );

        _calculator = new CobCalculator(
            iobCalculator,
            sensitivityResolver.Object,
            carbRatioResolver.Object,
            therapySettings.Object,
            _apsSnapshotRepo.Object
        );
    }

    #region TherapySnapshot overload (async-free chart hot path)

    // Snapshot whose in-memory lookups equal the mocked resolvers (sens 50, carb ratio 18,
    // carb absorption 30, DIA 3). With no device snapshots present, the snapshot
    // overload must reproduce the async path's COB exactly.
    private static TherapySnapshot MatchingSnapshot() => new(
        dia: DefaultDIA,
        carbsPerHour: CarbAbsorptionRate,
        timezone: null,
        ccpPercentage: null,
        ccpTimeshiftMs: 0,
        sensitivityEntries: new[] { new ScheduleEntry { TimeAsSeconds = 0, Value = DefaultSensitivity } },
        carbRatioEntries: new[] { new ScheduleEntry { TimeAsSeconds = 0, Value = CarbRatio } });

    [Fact]
    public async Task CalculateFromTreatmentsAsync_WithNoCarbIntakes_IsAZeroCobThatIsNotDecaying()
    {
        var result = await _calculator.CalculateFromTreatmentsAsync([], null, null, PumpSuspensions.None, 1_000_000);

        Assert.NotNull(result);
        Assert.Equal(0, result.Cob);
        Assert.Equal(0, result.DecayedBy);
        Assert.Equal(0, result.IsDecaying);
        Assert.Equal(0, result.RawCarbImpact);
    }

    [Fact]
    public async Task FromCarbIntakes_SnapshotOverload_MatchesAsyncPath_WhenNoDeviceSnapshots()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var carbs = new List<CarbIntake>
        {
            new() { Carbs = 50, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 45 * 60 * 1000).UtcDateTime },
            new() { Carbs = 20, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 100 * 60 * 1000).UtcDateTime },
        };
        var boluses = new List<Bolus>
        {
            new() { Insulin = 3.0, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 60 * 60 * 1000).UtcDateTime },
            new() { Insulin = 1.5, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 20 * 60 * 1000).UtcDateTime },
        };
        var tempBasals = new List<TempBasal>
        {
            new()
            {
                StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 50 * 60 * 1000).UtcDateTime,
                EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 20 * 60 * 1000).UtcDateTime,
                Rate = 1.8,
                ScheduledRate = null,
                Origin = TempBasalOrigin.Algorithm,
            },
        };

        var viaAsync = (await _calculator.FromCarbIntakesAsync(carbs, boluses, tempBasals, PumpSuspensions.None, now)).Value();
        var viaSnapshot = _calculator.FromCarbIntakes(carbs, boluses, tempBasals, MatchingSnapshot(), (_, _) => DefaultBasalRate, now).Value();

        Assert.Equal(viaAsync.Cob, viaSnapshot.Cob, 6);
        Assert.Equal(viaAsync.DecayedBy, viaSnapshot.DecayedBy);
        Assert.Equal(viaAsync.IsDecaying, viaSnapshot.IsDecaying);
        Assert.Equal(viaAsync.RawCarbImpact.GetValueOrDefault(), viaSnapshot.RawCarbImpact.GetValueOrDefault(), 6);
        Assert.True(viaSnapshot.Cob > 0, "sanity: the scenario should produce non-zero COB");
    }

    [Fact]
    public async Task FromCarbIntakes_RunningTemp_DelaysCarbsOnlyByWhatItDeliveredByNow()
    {
        // The carb delay reads insulin activity at the future decay time. A temp still running must
        // count only what it delivered by now, exactly as if it had ended now. The snapshot path takes
        // pieces, which always carry an end, so a temp due to end later stands in for a running one.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var carbs = new List<CarbIntake>
        {
            new() { Carbs = 50, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 45 * 60 * 1000).UtcDateTime },
        };
        List<Bolus> boluses =
        [
            new() { Insulin = 1.0, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 45 * 60 * 1000).UtcDateTime },
        ];
        TempBasal HighTemp(long? end) => new()
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 30 * 60 * 1000).UtcDateTime,
            EndTimestamp = end is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).UtcDateTime : null,
            Rate = 10.0,
            Origin = TempBasalOrigin.Algorithm,
        };

        var runningSnapshot = _calculator.FromCarbIntakes(carbs, boluses, [HighTemp(now + 30 * 60 * 1000)], MatchingSnapshot(), (_, _) => DefaultBasalRate, now).Value();
        var endedSnapshot = _calculator.FromCarbIntakes(carbs, boluses, [HighTemp(now)], MatchingSnapshot(), (_, _) => DefaultBasalRate, now).Value();
        var runningAsync = (await _calculator.FromCarbIntakesAsync(carbs, boluses, [HighTemp(null)], PumpSuspensions.None, now)).Value();
        var endedAsync = (await _calculator.FromCarbIntakesAsync(carbs, boluses, [HighTemp(now)], PumpSuspensions.None, now)).Value();
        var withoutTemp = (await _calculator.FromCarbIntakesAsync(carbs, boluses, [], PumpSuspensions.None, now)).Value();

        Assert.Equal(endedSnapshot.DecayedBy, runningSnapshot.DecayedBy);
        Assert.Equal(endedAsync.DecayedBy, runningAsync.DecayedBy);
        Assert.True(endedAsync.DecayedBy > withoutTemp.DecayedBy, "the temp's insulin must reach the carb delay");
        Assert.True(endedSnapshot.DecayedBy > withoutTemp.DecayedBy, "the temp's insulin must reach the carb delay");
    }

    [Fact]
    public async Task CalculateTotal_WithoutCarbs_MakesNoResolverRead()
    {
        var sensitivityResolver = new Mock<ISensitivityResolver>(MockBehavior.Strict);
        var carbRatioResolver = new Mock<ICarbRatioResolver>(MockBehavior.Strict);
        var therapySettings = new Mock<ITherapySettingsResolver>(MockBehavior.Strict);
        var apsSnapshotRepo = new Mock<IApsSnapshotRepository>();
        apsSnapshotRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var iobCalculator = new IobCalculator(
            therapySettings.Object,
            sensitivityResolver.Object,
            Mock.Of<IBasalSegmentService>(MockBehavior.Strict),
            Mock.Of<IApsSnapshotRepository>(MockBehavior.Strict),
            Mock.Of<IPumpSnapshotRepository>(MockBehavior.Strict),
            Mock.Of<IStateSpanRepository>(MockBehavior.Strict));
        var calculator = new CobCalculator(
            iobCalculator,
            sensitivityResolver.Object,
            carbRatioResolver.Object,
            therapySettings.Object,
            apsSnapshotRepo.Object);

        var result = (await calculator.CalculateTotalAsync([], null, null, PumpSuspensions.None, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).Value();

        Assert.Equal(0, result.Cob);
        therapySettings.VerifyNoOtherCalls();
        sensitivityResolver.VerifyNoOtherCalls();
        carbRatioResolver.VerifyNoOtherCalls();
    }

    [Fact]
    public void FromCarbIntakes_SnapshotOverload_MakesNoResolverCall()
    {
        var sensitivityResolver = new Mock<ISensitivityResolver>(MockBehavior.Strict);
        var carbRatioResolver = new Mock<ICarbRatioResolver>(MockBehavior.Strict);
        var therapySettings = new Mock<ITherapySettingsResolver>(MockBehavior.Strict);
        var iobCalculator = new IobCalculator(
            therapySettings.Object,
            sensitivityResolver.Object,
            Mock.Of<IBasalSegmentService>(MockBehavior.Strict),
            Mock.Of<IApsSnapshotRepository>(MockBehavior.Strict),
            Mock.Of<IPumpSnapshotRepository>(MockBehavior.Strict),
            Mock.Of<IStateSpanRepository>(MockBehavior.Strict));
        var calculator = new CobCalculator(
            iobCalculator,
            sensitivityResolver.Object,
            carbRatioResolver.Object,
            therapySettings.Object,
            Mock.Of<IApsSnapshotRepository>(MockBehavior.Strict));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var carbs = new List<CarbIntake>
        {
            new() { Carbs = 40, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 30 * 60 * 1000).UtcDateTime },
            new() { Carbs = 20, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 10 * 60 * 1000).UtcDateTime },
        };
        var boluses = new List<Bolus>
        {
            new() { Insulin = 2.0, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 25 * 60 * 1000).UtcDateTime },
        };

        var result = calculator.FromCarbIntakes(carbs, boluses, [], MatchingSnapshot(), (_, _) => DefaultBasalRate, now).Value();

        Assert.True(result.Cob > 0);
        therapySettings.VerifyNoOtherCalls();
        sensitivityResolver.VerifyNoOtherCalls();
        carbRatioResolver.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FromCarbIntakes_FirstCarbWithNoBoluses_AsyncAndSnapshotAgree()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var carbs = new List<CarbIntake>
        {
            new() { Carbs = 50, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 30 * 60 * 1000).UtcDateTime },
        };

        var viaAsync = (await _calculator.FromCarbIntakesAsync(carbs, null, null, PumpSuspensions.None, now)).Value();
        var viaSnapshot = _calculator.FromCarbIntakes(carbs, null, null, MatchingSnapshot(), (_, _) => DefaultBasalRate, now).Value();

        Assert.Equal(viaAsync.Cob, viaSnapshot.Cob, 6);
        Assert.Equal(viaAsync.DecayedBy, viaSnapshot.DecayedBy);
        Assert.True(viaSnapshot.Cob > 0);
    }

    [Fact]
    public async Task FromCarbIntakes_MissingInsulinActivity_DelaysCarbsAsZeroActivityDoes()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var carbs = new List<CarbIntake>
        {
            new() { Carbs = 30, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 180 * 60 * 1000).UtcDateTime },
            new() { Carbs = 30, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 30 * 60 * 1000).UtcDateTime },
        };

        CobCalculator WithActivity(Func<long, double?> activityAt)
        {
            var iob = new Mock<IIobCalculator>();
            iob.Setup(i => i.CalculateTotalAsync(
                    It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(),
                    It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((List<Bolus> _, List<TempBasal>? _, PumpSuspensions _, long t, long? _, bool _, CancellationToken _) =>
                    new IobResult { Iob = 0, Activity = activityAt(t), ReportedByDevice = activityAt(t) is null });
            return new CobCalculator(
                iob.Object,
                Mock.Of<ISensitivityResolver>(r => r.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(DefaultSensitivity)),
                Mock.Of<ICarbRatioResolver>(r => r.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(CarbRatio)),
                Mock.Of<ITherapySettingsResolver>(r => r.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(CarbAbsorptionRate)),
                Mock.Of<IApsSnapshotRepository>());
        }

        var missing = (await WithActivity(t => t > now ? null : 1.0).FromCarbIntakesAsync(carbs, null, null, PumpSuspensions.None, now)).Value();
        var zero = (await WithActivity(t => t > now ? 0.0 : 1.0).FromCarbIntakesAsync(carbs, null, null, PumpSuspensions.None, now)).Value();
        var none = (await WithActivity(_ => 0.0).FromCarbIntakesAsync(carbs, null, null, PumpSuspensions.None, now)).Value();

        Assert.Equal(zero.DecayedBy, missing.DecayedBy);
        Assert.Equal(zero.Cob, missing.Cob, 6);
        Assert.True(missing.DecayedBy > none.DecayedBy, "sanity: the earlier activity must delay the carbs");
    }

    #endregion

    #region CalculateTotalAsync Tests

    [Fact]
    public async Task CalculateTotal_RecentCarbs_ShouldReturnNonZeroCob()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var carbIntakes = new List<CarbIntake>
        {
            new()
            {
                Carbs = 50,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 30 * 60 * 1000).UtcDateTime,
            },
        };

        var result = (await _calculator.CalculateTotalAsync(carbIntakes, null, null, PumpSuspensions.None, now)).Value();

        Assert.True(result.Cob > 0, "50g carbs 30 min ago should have non-zero COB");
        Assert.True(result.Cob <= 50, "COB should not exceed total carbs");
    }

    [Fact]
    public async Task CalculateTotal_FullyAbsorbedCarbs_ShouldReturnZeroCob()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var carbIntakes = new List<CarbIntake>
        {
            new()
            {
                Carbs = 10,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 8 * 60 * 60 * 1000).UtcDateTime,
            },
        };

        var result = (await _calculator.CalculateTotalAsync(carbIntakes, null, null, PumpSuspensions.None, now)).Value();

        Assert.Equal(0.0, result.Cob);
    }

    [Fact]
    public async Task CalculateTotal_CustomAbsorptionTime_UsesOverride()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var fastIntake = new CarbIntake
        {
            Carbs = 30,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 90 * 60 * 1000).UtcDateTime,
            AbsorptionTime = 60,
        };
        var slowIntake = new CarbIntake
        {
            Carbs = 30,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 90 * 60 * 1000).UtcDateTime,
            AbsorptionTime = 240,
        };

        var fastResult = (await _calculator.CalculateTotalAsync(new List<CarbIntake> { fastIntake }, null, null, PumpSuspensions.None, now)).Value();
        var slowResult = (await _calculator.CalculateTotalAsync(new List<CarbIntake> { slowIntake }, null, null, PumpSuspensions.None, now)).Value();

        Assert.True(slowResult.Cob > fastResult.Cob,
            "Slow absorption (240 min) should have more COB remaining than fast absorption (60 min)");
    }

    #endregion

    #region FromCarbIntakes Tests

    [Fact]
    public async Task FromCarbIntakes_MultipleCarbIntakes_AggregatesCob()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var carbIntakes = new List<CarbIntake>
        {
            new()
            {
                Carbs = 30,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 30 * 60 * 1000).UtcDateTime,
            },
            new()
            {
                Carbs = 20,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 15 * 60 * 1000).UtcDateTime,
            },
        };

        var result = (await _calculator.FromCarbIntakesAsync(carbIntakes, null, null, PumpSuspensions.None, now)).Value();

        Assert.True(result.Cob > 0, "Multiple recent carb intakes should produce non-zero COB");
        Assert.True(result.Cob <= 50, "COB should not exceed total carbs (30 + 20)");
    }

    [Fact]
    public async Task FromCarbIntakes_TracksLastCarbs()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var olderIntake = new CarbIntake
        {
            Carbs = 30,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 60 * 60 * 1000).UtcDateTime,
        };
        var newerIntake = new CarbIntake
        {
            Carbs = 20,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 15 * 60 * 1000).UtcDateTime,
        };

        var result = (await _calculator.FromCarbIntakesAsync(
            new List<CarbIntake> { olderIntake, newerIntake },
            null,
            null,
            PumpSuspensions.None,
            now
        )).Value();

        Assert.NotNull(result.LastCarbs);
        Assert.Equal(20, result.LastCarbs!.Carbs);
    }

    #endregion

    #region CalculateTotalAsync device-value preference

    [Fact]
    public async Task CalculateTotalAsync_TakesASnapshotStampedAfterTheInstant_OnlyWhenLive()
    {
        const long at = 1_750_000_200_000;
        _apsSnapshotRepo
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsSnapshot { Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at + 2 * 60 * 1000).UtcDateTime, Cob = 45 }]);

        var live = await _calculator.CalculateTotalAsync([], null, null, PumpSuspensions.None, at, live: true);
        var past = await _calculator.CalculateTotalAsync([], null, null, PumpSuspensions.None, at);

        Assert.Equal((45.0, "OpenAPS"), (live!.Cob, live.Source));
        Assert.Equal((0.0, "Care Portal"), (past!.Cob, past.Source));
    }

    [Fact]
    public async Task CalculateTotalAsync_DeviceReportsZeroCob_ZeroIsAccepted()
    {
        // COB of exactly zero from the device means "no carbs on board" and must win over a
        // local recomputation that still sees recent carb treatments decaying.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        _apsSnapshotRepo
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new ApsSnapshot
                {
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 2 * 60 * 1000).UtcDateTime,
                    Cob = 0.0,
                },
            });

        var carbIntakes = new List<CarbIntake>
        {
            new()
            {
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 30 * 60 * 1000).UtcDateTime,
                Carbs = 60.0,
            },
        };

        var result = (await _calculator.CalculateTotalAsync(carbIntakes, null, null, PumpSuspensions.None, now)).Value();

        Assert.Equal(0.0, result.Cob);
        Assert.NotEqual("Care Portal", result.Source);
    }

    [Fact]
    public async Task CalculateTotalAsync_HistoricalTime_DeviceAgeMeasuredAgainstRequestedInstant()
    {
        // A query for a past instant must judge snapshot freshness against that instant, not the
        // wall clock — otherwise every historical snapshot looks stale and is silently discarded.
        var historical = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds();

        _apsSnapshotRepo
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new ApsSnapshot
                {
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(historical - 5 * 60 * 1000).UtcDateTime,
                    Cob = 25.0,
                },
            });

        var result = (await _calculator.CalculateTotalAsync(new List<CarbIntake>(), null, null, PumpSuspensions.None, historical)).Value();

        Assert.Equal(25.0, result.Cob);
    }

    private static string Iso(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).ToString("O");

    private static ApsSnapshot SnapshotAt(long statusMills, AidAlgorithm algorithm) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(statusMills).UtcDateTime,
        AidAlgorithm = algorithm,
        Cob = 25.0,
        Device = "device-1",
    };

    [Fact]
    public async Task CalculateTotalAsync_LoopDeviceCob_ReportsTheCobTimestampNotTheStatusTime()
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, AidAlgorithm.Loop);
        snapshot.LoopJson = $$$"""{"cob":{"cob":25,"timestamp":"{{{Iso(Now - 4 * Minute)}}}"}}""";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.True(result!.ReportedByDevice);
        Assert.Equal("device-1", result.Device);
        Assert.Equal(Now - 4 * Minute, result.Mills);
    }

    [Fact]
    public async Task CalculateTotalAsync_OpenApsDeviceCob_ReportsTheLaterOfEnactedAndSuggested()
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, AidAlgorithm.OpenAps);
        snapshot.SuggestedJson = $$"""{"COB":25,"timestamp":"{{Iso(Now - 7 * Minute)}}"}""";
        snapshot.EnactedJson = $$"""{"COB":25,"timestamp":"{{Iso(Now - 5 * Minute)}}"}""";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.Equal(Now - 5 * Minute, result!.Mills);
    }

    private async Task<CobResult?> DeviceCobFromAsync(params ApsSnapshot[] snapshots)
    {
        _apsSnapshotRepo
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshots);

        return await _calculator.CalculateTotalAsync(new List<CarbIntake>(), null, null, PumpSuspensions.None, Now);
    }

    private static ApsSnapshot LoopCobAt(long statusMills, long cobMills, double cob) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(statusMills).UtcDateTime,
        AidAlgorithm = AidAlgorithm.Loop,
        Cob = cob,
        LoopJson = $$$"""{"cob":{"cob":{{{cob}}},"timestamp":"{{{Iso(cobMills)}}}"}}""",
    };

    private static ApsSnapshot UndatedOpenApsCobAt(long statusMills, double cob) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(statusMills).UtcDateTime,
        AidAlgorithm = AidAlgorithm.OpenAps,
        Cob = cob,
        SuggestedJson = $$"""{"COB":{{cob}}}""",
    };

    [Fact]
    public async Task CalculateTotalAsync_AnUndatedDeviceCobOfAnOlderStatus_DoesNotBeatADatedOne()
    {
        var undated = UndatedOpenApsCobAt(Now - 8 * Minute, cob: 30);
        var dated = LoopCobAt(Now - 5 * Minute, cobMills: Now - 5 * Minute, cob: 10);

        var result = await DeviceCobFromAsync(undated, dated);

        Assert.Equal((10, Now - 5 * Minute), (result!.Cob, result.Mills));
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(11, false)]
    [InlineData(30, false)]
    public async Task CalculateTotalAsync_AnUndatedDeviceCob_IsDroppedOnceItsStatusIsOverTenMinutesOld(int statusMinutesAgo, bool reported)
    {
        var result = await DeviceCobFromAsync(UndatedOpenApsCobAt(Now - statusMinutesAgo * Minute, cob: 30));

        Assert.Equal(reported, result?.ReportedByDevice == true);
    }

    [Fact]
    public async Task CalculateTotalAsync_TwoDeviceCobs_TakesTheOneComputedLast_NotTheOneUploadedLast()
    {
        var uploadedLast = LoopCobAt(Now - 1 * Minute, cobMills: Now - 8 * Minute, cob: 11);
        var computedLast = LoopCobAt(Now - 5 * Minute, cobMills: Now - 5 * Minute, cob: 22);

        var result = await DeviceCobFromAsync(uploadedLast, computedLast);

        Assert.Equal(22, result!.Cob);
        Assert.Equal(Now - 5 * Minute, result.Mills);
    }

    [Fact]
    public async Task CalculateTotalAsync_DeviceCobComputedMoreThanTenMinutesAgo_FallsBackToTheCalculation()
    {
        var uploadedJustNow = LoopCobAt(Now - 1 * Minute, cobMills: Now - 11 * Minute, cob: 11);

        var result = await DeviceCobFromAsync(uploadedJustNow);

        Assert.False(result!.ReportedByDevice);
    }

    [Fact]
    public async Task CalculateTotalAsync_DeviceCobComputedTenMinutesAgo_StillCounts()
    {
        var result = await DeviceCobFromAsync(LoopCobAt(Now - 1 * Minute, cobMills: Now - 10 * Minute, cob: 11));

        Assert.Equal(11, result!.Cob);
    }

    [Fact]
    public async Task CalculateTotalAsync_ANewerSnapshotWithNoCob_DoesNotHideAnOlderDeviceCob()
    {
        var withCob = LoopCobAt(Now - 4 * Minute, cobMills: Now - 4 * Minute, cob: 11);
        var withoutCob = new ApsSnapshot
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - 1 * Minute).UtcDateTime,
            AidAlgorithm = AidAlgorithm.Loop,
        };

        var result = await DeviceCobFromAsync(withoutCob, withCob);

        Assert.Equal(11, result!.Cob);
    }

    [Fact]
    public async Task CalculateTotalAsync_NativeOpenApsSnapshotWhoseCommandsHoldNoCob_KeepsItsCobColumn()
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, AidAlgorithm.OpenAps);
        snapshot.Cob = 99;
        snapshot.SuggestedJson = $$"""{"timestamp":"{{Iso(Now - 3 * Minute)}}"}""";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.True(result!.ReportedByDevice);
        Assert.Equal(99, result.Cob);
        Assert.Equal(Now - 2 * Minute, result.Mills);
    }

    [Fact]
    public async Task CalculateTotalAsync_DecomposedOpenApsStatusWhoseCommandsHoldNoCob_ReportsNoDeviceCob()
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, AidAlgorithm.OpenAps);
        snapshot.LegacyId = "6850a1b2c3d4e5f6a7b8c9d0";
        snapshot.Cob = 99;
        snapshot.SuggestedJson = $$"""{"timestamp":"{{Iso(Now - 3 * Minute)}}"}""";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.False(result!.ReportedByDevice);
    }

    [Fact]
    public async Task CalculateTotalAsync_DecomposedOpenApsStatusWithNoCommand_ReportsNoDeviceCob()
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, AidAlgorithm.OpenAps);
        snapshot.LegacyId = "6850a1b2c3d4e5f6a7b8c9d0";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.False(result!.ReportedByDevice);
    }

    [Fact]
    public async Task CalculateTotalAsync_ACommandCob_WinsOverTheCobColumn()
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, AidAlgorithm.OpenAps);
        snapshot.Cob = 99;
        snapshot.SuggestedJson = $$"""{"COB":30,"timestamp":"{{Iso(Now - 3 * Minute)}}"}""";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.Equal(30, result!.Cob);
    }

    [Fact]
    public async Task CalculateTotalAsync_OpenApsCob_TakesTheNewerCommandThatCarriesOne()
    {
        var snapshot = SnapshotAt(Now - 1 * Minute, AidAlgorithm.OpenAps);
        snapshot.EnactedJson = $$"""{"COB":30,"timestamp":"{{Iso(Now - 3 * Minute)}}"}""";
        snapshot.SuggestedJson = $$"""{"timestamp":"{{Iso(Now - 1 * Minute)}}"}""";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.Equal(30, result!.Cob);
        Assert.Equal(Now - 3 * Minute, result.Mills);
    }

    [Fact]
    public async Task CalculateTotalAsync_OpenApsCommandsWithEqualTimes_PreferTheSuggestedCob()
    {
        var snapshot = SnapshotAt(Now - 1 * Minute, AidAlgorithm.OpenAps);
        snapshot.EnactedJson = $$"""{"COB":30,"timestamp":"{{Iso(Now - 3 * Minute)}}"}""";
        snapshot.SuggestedJson = $$"""{"COB":40,"timestamp":"{{Iso(Now - 3 * Minute)}}"}""";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.Equal(40, result!.Cob);
    }

    [Fact]
    public async Task CalculateTotalAsync_NativeOpenApsSnapshotWithNoStoredCommand_ReportsItsCob()
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, AidAlgorithm.OpenAps);

        var result = await DeviceCobFromAsync(snapshot);

        Assert.Equal(25, result!.Cob);
    }

    [Fact]
    public async Task CalculateTotalAsync_OpenApsCommandWithNoTimestamp_IsDatedByTheStatus()
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, AidAlgorithm.OpenAps);
        snapshot.EnactedJson = """{"COB":30}""";

        var result = await DeviceCobFromAsync(snapshot);

        Assert.Equal(Now - 2 * Minute, result!.Mills);
    }

    [Fact]
    public async Task TheDeviceCob_ThePointReadAndTheSeriesReadChoose_IsTheSameWhereTheCobTimeLagsTheUpload()
    {
        var uploadedLast = LoopCobAt(Now - 1 * Minute, cobMills: Now - 8 * Minute, cob: 11);
        var computedLast = LoopCobAt(Now - 5 * Minute, cobMills: Now - 5 * Minute, cob: 22);
        ApsSnapshot[] snapshots = [uploadedLast, computedLast];

        var point = await DeviceCobFromAsync(snapshots);
        var series = DeviceReadings.Of(snapshots.Select(ApsStoredColumns.IobCobPoint), null).At(Now, live: true).Cob;

        Assert.Equal(22, point!.Cob);
        Assert.Equal(point.Cob, series!.Value.Cob);
        Assert.Equal(point.Mills, series.Value.CobMills);
    }

    [Fact]
    public async Task TheDeviceCob_ThePointReadAndTheSeriesReadDrop_IsTheSameOnceTheCobTimeIsOverTenMinutesOld()
    {
        ApsSnapshot[] snapshots = [LoopCobAt(Now - 1 * Minute, cobMills: Now - 12 * Minute, cob: 11)];

        var point = await DeviceCobFromAsync(snapshots);
        var series = DeviceReadings.Of(snapshots.Select(ApsStoredColumns.IobCobPoint), null).At(Now, live: true).Cob;

        Assert.False(point!.ReportedByDevice);
        Assert.Null(series);
    }

    [Fact]
    public async Task GetDeviceCobAsync_ReadsTheNewestSnapshotsFirst()
    {
        _apsSnapshotRepo
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([LoopCobAt(Now - 1 * Minute, cobMills: Now - 1 * Minute, cob: 11)]);

        var result = await _calculator.CalculateTotalAsync(new List<CarbIntake>(), null, null, PumpSuspensions.None, Now);

        Assert.Equal(11, result!.Cob);
    }

    [Theory]
    [InlineData(AidAlgorithm.Loop, """{"cob":{"cob":25}}""")]
    [InlineData(AidAlgorithm.Loop, "not json")]
    [InlineData(AidAlgorithm.OpenAps, null)]
    public async Task CalculateTotalAsync_DeviceCobWithNoCobTimestamp_ReportsTheStatusTime(AidAlgorithm algorithm, string? loopJson)
    {
        var snapshot = SnapshotAt(Now - 2 * Minute, algorithm);
        snapshot.LoopJson = loopJson;

        var result = await DeviceCobFromAsync(snapshot);

        Assert.Equal(Now - 2 * Minute, result!.Mills);
    }

    #endregion

    #region No insulin action time

    private const long Minute = 60 * 1000;
    private const long Now = 1_750_000_200_000;

    private static readonly TreatmentInsulinContext FiveHourContext = new() { Dia = 5.0, Peak = 55 };

    private static CobCalculator CalculatorWithDia(double? dia) => CalculatorWith(dia, CarbRatio, CarbAbsorptionRate);

    private static CobCalculator CalculatorWith(double? dia, double? carbRatio, double? carbAbsorptionRate) =>
        CalculatorAcrossTime(dia, _ => carbRatio, _ => carbAbsorptionRate);

    private static CobCalculator CalculatorAcrossTime(
        double? dia, Func<long, double?> carbRatioAt, Func<long, double?> carbAbsorptionRateAt,
        double? sensitivityValue = DefaultSensitivity, bool takesNoInsulin = false)
    {
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity
            .Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sensitivityValue);
        var carbRatios = new Mock<ICarbRatioResolver>();
        carbRatios
            .Setup(c => c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => carbRatioAt(t));
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings
            .Setup(t => t.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => carbAbsorptionRateAt(t));
        therapySettings
            .Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dia);
        therapySettings.Setup(t => t.TakesNoInsulinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(takesNoInsulin);
        var aps = new Mock<IApsSnapshotRepository>();
        aps
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<ApsSnapshot>());
        var pump = new Mock<IPumpSnapshotRepository>();
        pump
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<PumpSnapshot>());

        var iob = new IobCalculator(
            therapySettings.Object, sensitivity.Object, MockBasalSegments.Flat(DefaultBasalRate).Object,
            aps.Object, pump.Object, MockStateSpans.Empty().Object);
        return new CobCalculator(
            iob, sensitivity.Object, carbRatios.Object, therapySettings.Object, aps.Object);
    }

    private static TherapySnapshot SnapshotWithoutDia() => new(
        dia: null,
        carbsPerHour: CarbAbsorptionRate,
        timezone: null,
        ccpPercentage: null,
        ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = DefaultSensitivity }],
        carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = CarbRatio }]);

    private static List<CarbIntake> CarbsAt(long mills, double grams) =>
        [new() { Carbs = grams, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime }];

    private static Bolus BolusAt(long mills, double units, TreatmentInsulinContext? context = null) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime,
        Insulin = units,
        InsulinContext = context,
    };

    [Fact]
    public async Task NoDia_CarbsBesideABolusWithoutACurve_AreUnknown()
    {
        var result = await CalculatorWithDia(null).CalculateTotalAsync(
            CarbsAt(Now - 30 * Minute, 40), [BolusAt(Now - 30 * Minute, 3.0)], null, PumpSuspensions.None, Now);

        Assert.Null(result);
    }

    [Fact]
    public async Task NoDia_CarbsBesideAZeroTempUnderASchedule_AreUnknown()
    {
        var temp = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - 30 * Minute).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now).UtcDateTime,
            Rate = 0,
            Origin = TempBasalOrigin.Algorithm,
        };

        var result = await CalculatorWithDia(null).CalculateTotalAsync(
            CarbsAt(Now - 30 * Minute, 40), [], [temp], PumpSuspensions.None, Now);

        Assert.Null(result);
    }

    [Fact]
    public async Task NoDia_CarbsBesideABolusWithItsOwnCurve_AreTheSameAsWithADia()
    {
        var carbs = CarbsAt(Now - 30 * Minute, 40);
        List<Bolus> boluses = [BolusAt(Now - 30 * Minute, 3.0, FiveHourContext)];

        var withoutDia = await CalculatorWithDia(null).CalculateTotalAsync(carbs, boluses, null, PumpSuspensions.None, Now);
        var withDia = await CalculatorWithDia(3.0).CalculateTotalAsync(carbs, boluses, null, PumpSuspensions.None, Now);

        Assert.NotNull(withoutDia);
        Assert.True(withoutDia!.Cob > 0, "40 g eaten 30 minutes ago are still on board");
        Assert.Equal(withDia!.Cob, withoutDia.Cob);
    }

    [Fact]
    public async Task NoDia_CarbsWithNoInsulin_AreKnown()
    {
        var withoutDia = await CalculatorWithDia(null).CalculateTotalAsync(
            CarbsAt(Now - 30 * Minute, 40), [], null, PumpSuspensions.None, Now);
        var withDia = await CalculatorWithDia(3.0).CalculateTotalAsync(
            CarbsAt(Now - 30 * Minute, 40), [], null, PumpSuspensions.None, Now);

        Assert.NotNull(withoutDia);
        Assert.Equal(withDia!.Cob, withoutDia!.Cob);
    }

    [Fact]
    public void NoDia_TheSnapshotPath_IsUnknownBesideInsulinWithoutACurve_AndKnownBesideOneWithIt()
    {
        var carbs = CarbsAt(Now - 30 * Minute, 40);

        var unknown = _calculator.FromCarbIntakes(
            carbs, [BolusAt(Now - 30 * Minute, 3.0)], null, SnapshotWithoutDia(), (_, _) => DefaultBasalRate, Now);
        var known = _calculator.FromCarbIntakes(
            carbs, [BolusAt(Now - 30 * Minute, 3.0, FiveHourContext)], null, SnapshotWithoutDia(), (_, _) => DefaultBasalRate, Now);

        Assert.Null(unknown);
        Assert.NotNull(known);
        Assert.True(known!.Cob > 0);
    }

    #endregion

    #region No carb settings

    private static TherapySnapshot SnapshotWith(double? carbsPerHour, double? carbRatio) => new(
        dia: DefaultDIA,
        carbsPerHour: carbsPerHour,
        timezone: null,
        ccpPercentage: null,
        ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = DefaultSensitivity }],
        carbRatioEntries: carbRatio is { } ratio ? [new ScheduleEntry { TimeAsSeconds = 0, Value = ratio }] : null);

    [Fact]
    public async Task NoAbsorptionRate_CarbsOnBoard_AreUnknown()
    {
        var result = await CalculatorWith(DefaultDIA, CarbRatio, null).CalculateTotalAsync(
            CarbsAt(Now - 30 * Minute, 40), [], null, PumpSuspensions.None, Now);

        Assert.Null(result);
    }

    [Fact]
    public async Task NoCarbRatio_CarbsWhoseDelayNeedsIt_AreUnknown()
    {
        var result = await CalculatorWith(DefaultDIA, null, CarbAbsorptionRate).CalculateTotalAsync(
            CarbsAt(Now - 30 * Minute, 40), [], null, PumpSuspensions.None, Now);

        Assert.Null(result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DefaultSensitivity)]
    public async Task APersonWhoTakesNoInsulin_NeedsNoCarbRatio_TheirCarbsAbsorbAtTheRateAlone(double? sensitivity)
    {
        var carbs = CarbsAt(Now - 60 * Minute, 45);
        var snapshot = new TherapySnapshot(
            null, CarbAbsorptionRate, null, null, 0,
            sensitivity is { } value ? [new ScheduleEntry { TimeAsSeconds = 0, Value = value }] : null,
            carbRatioEntries: null, takesNoInsulin: true);

        var live = await CalculatorAcrossTime(null, _ => null, _ => CarbAbsorptionRate, sensitivity, takesNoInsulin: true)
            .CalculateTotalAsync(carbs, [], null, PumpSuspensions.None, Now);
        var chart = _calculator.FromCarbIntakes(carbs, [], null, snapshot, (_, _) => null, Now);

        Assert.Equal(25, live!.Cob, 6);
        Assert.Equal(25, chart!.Cob, 6);
        Assert.Null(live.RawCarbImpact);
    }

    [Fact]
    public async Task APersonWhoTakesNoInsulin_StillNeedsTheAbsorptionRate_AndIsAskedForNothingElse()
    {
        var live = new List<IReadOnlyList<MissingTherapySetting>>();
        var chart = new List<IReadOnlyList<MissingTherapySetting>>();
        var carbs = CarbsAt(Now - 60 * Minute, 45);

        Assert.Null(await CalculatorAcrossTime(null, _ => null, _ => null, takesNoInsulin: true)
            .CalculateTotalAsync(carbs, [], null, PumpSuspensions.None, Now, onUnknown: live.Add));
        Assert.Null(_calculator.FromCarbIntakes(
            carbs, [], null, new TherapySnapshot(null, null, null, null, 0, null, null, takesNoInsulin: true),
            (_, _) => null, Now, chart.Add));

        Assert.Equal([MissingTherapySetting.AbsorptionRate], Assert.Single(live));
        Assert.Equal([MissingTherapySetting.AbsorptionRate], Assert.Single(chart));
    }

    [Fact]
    public async Task NoCarbRatio_CarbsLongPastTheDelay_AreAKnownZero_WithNoCarbImpact()
    {
        // 30 g at 30 g/h were gone 80 minutes after eating, more than ten hours before now, so the
        // carb delay, the only step that reads the carb ratio, does not run.
        var result = await CalculatorWith(DefaultDIA, null, CarbAbsorptionRate).CalculateTotalAsync(
            CarbsAt(Now - 12 * 60 * Minute, 30), [], null, PumpSuspensions.None, Now);

        Assert.NotNull(result);
        Assert.Equal(0, result!.Cob);
        Assert.Null(result.RawCarbImpact);
    }

    [Fact]
    public async Task NoCarbSettings_CarbsNotYetEaten_AreAKnownZero()
    {
        var result = await CalculatorWith(DefaultDIA, null, null).CalculateTotalAsync(
            CarbsAt(Now + 10 * Minute, 40), [], null, PumpSuspensions.None, Now);

        Assert.NotNull(result);
        Assert.Equal(0, result!.Cob);
        Assert.Null(result.CarbsHr);
    }

    [Fact]
    public void NoCarbSettings_TheSnapshotPath_IsUnknownWithCarbsOnBoard()
    {
        var carbs = CarbsAt(Now - 30 * Minute, 40);

        var noRate = _calculator.FromCarbIntakes(carbs, [], null, SnapshotWith(null, CarbRatio), (_, _) => DefaultBasalRate, Now);
        var noRatio = _calculator.FromCarbIntakes(carbs, [], null, SnapshotWith(CarbAbsorptionRate, null), (_, _) => DefaultBasalRate, Now);
        var both = _calculator.FromCarbIntakes(carbs, [], null, SnapshotWith(CarbAbsorptionRate, CarbRatio), (_, _) => DefaultBasalRate, Now);

        Assert.Null(noRate);
        Assert.Null(noRatio);
        Assert.NotNull(both);
        Assert.True(both!.Cob > 0);
    }

    [Fact]
    public void WhileCarbsDecay_TheCarbImpact_IsTheirRateAsGlucosePerMinute()
    {
        var result = _calculator.FromCarbIntakes(
            CarbsAt(Now - 30 * Minute, 40), [], null, SnapshotWith(CarbAbsorptionRate, CarbRatio), (_, _) => DefaultBasalRate, Now);

        Assert.Equal(1, result!.IsDecaying);
        Assert.Equal(CarbAbsorptionRate, result.CarbsHr);
        Assert.Equal(DefaultSensitivity / CarbRatio * CarbAbsorptionRate / 60.0, result.RawCarbImpact!.Value, 9);
    }

    [Fact]
    public void NoCarbSettings_TheSnapshotPath_WithNoCarbsOnBoard_IsAKnownZero()
    {
        var result = _calculator.FromCarbIntakes(
            CarbsAt(Now + 10 * Minute, 40), [], null, SnapshotWith(null, null), (_, _) => DefaultBasalRate, Now);

        Assert.NotNull(result);
        Assert.Equal(0, result!.Cob);
    }

    #endregion

    #region No sensitivity

    private static TherapySnapshot SnapshotWithSensitivity(bool set) => new(
        dia: DefaultDIA,
        carbsPerHour: CarbAbsorptionRate,
        timezone: null,
        ccpPercentage: null,
        ccpTimeshiftMs: 0,
        sensitivityEntries: set ? [new ScheduleEntry { TimeAsSeconds = 0, Value = DefaultSensitivity }] : null,
        carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = CarbRatio }]);

    private static readonly List<Bolus> BolusActingOnTheCarbs = [BolusAt(Now - 60 * Minute, 3.0)];

    [Fact]
    public async Task NoSensitivity_SkipsTheCarbDelay_AndCobStaysKnown_AsyncPath()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        var carbs = CarbsAt(Now - 45 * Minute, 50);

        var delayed = await CalculatorWithDia(DefaultDIA)
            .FromCarbIntakesAsync(carbs, BolusActingOnTheCarbs, null, PumpSuspensions.None, Now);
        var withoutDelay = await CalculatorWithDia(DefaultDIA)
            .FromCarbIntakesAsync(carbs, [], null, PumpSuspensions.None, Now);
        var noSensitivity = await CalculatorAcrossTime(DefaultDIA, _ => CarbRatio, _ => CarbAbsorptionRate, sensitivityValue: null)
            .FromCarbIntakesAsync(carbs, BolusActingOnTheCarbs, null, PumpSuspensions.None, Now, reported.Add);

        Assert.True(delayed!.DecayedBy > withoutDelay!.DecayedBy, "sanity: a known sensitivity delays the carbs");
        Assert.NotNull(noSensitivity);
        Assert.Equal(withoutDelay.DecayedBy, noSensitivity.DecayedBy);
        Assert.Equal(withoutDelay.Cob, noSensitivity.Cob, 9);
        Assert.Null(noSensitivity.RawCarbImpact);
        Assert.Empty(reported);
    }

    [Fact]
    public void NoSensitivity_SkipsTheCarbDelay_AndCobStaysKnown_SnapshotPath()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        var carbs = CarbsAt(Now - 45 * Minute, 50);

        var delayed = _calculator.FromCarbIntakes(
            carbs, BolusActingOnTheCarbs, null, SnapshotWithSensitivity(true), (_, _) => DefaultBasalRate, Now);
        var withoutDelay = _calculator.FromCarbIntakes(
            carbs, [], null, SnapshotWithSensitivity(true), (_, _) => DefaultBasalRate, Now);
        var noSensitivity = _calculator.FromCarbIntakes(
            carbs, BolusActingOnTheCarbs, null, SnapshotWithSensitivity(false), (_, _) => DefaultBasalRate, Now, reported.Add);

        Assert.True(delayed!.DecayedBy > withoutDelay!.DecayedBy, "sanity: a known sensitivity delays the carbs");
        Assert.NotNull(noSensitivity);
        Assert.Equal(withoutDelay.DecayedBy, noSensitivity.DecayedBy);
        Assert.Equal(withoutDelay.Cob, noSensitivity.Cob, 9);
        Assert.Null(noSensitivity.RawCarbImpact);
        Assert.Empty(reported);
    }

    [Fact]
    public async Task NoSensitivityAndNoDia_WithCarbsAndABolus_CobIsKnownWithNoDelay_AsyncPath()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        var carbs = CarbsAt(Now - 30 * Minute, 40);

        var withoutDelay = await CalculatorWithDia(DefaultDIA).FromCarbIntakesAsync(carbs, [], null, PumpSuspensions.None, Now);
        var result = await CalculatorAcrossTime(null, _ => CarbRatio, _ => CarbAbsorptionRate, sensitivityValue: null)
            .FromCarbIntakesAsync(carbs, UncurvedBolus, null, PumpSuspensions.None, Now, reported.Add);

        Assert.NotNull(result);
        Assert.Equal(withoutDelay!.DecayedBy, result.DecayedBy);
        Assert.Empty(reported);
    }

    [Fact]
    public void NoSensitivityAndNoDia_WithCarbsAndABolus_CobIsKnownWithNoDelay_SnapshotPath()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        var carbs = CarbsAt(Now - 30 * Minute, 40);
        var snapshot = new TherapySnapshot(
            null, CarbAbsorptionRate, null, null, 0, sensitivityEntries: null,
            carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = CarbRatio }]);

        var withoutDelay = _calculator.FromCarbIntakes(
            carbs, [], null, SnapshotWithSensitivity(true), (_, _) => DefaultBasalRate, Now);
        var result = _calculator.FromCarbIntakes(
            carbs, UncurvedBolus, null, snapshot, (_, _) => DefaultBasalRate, Now, reported.Add);

        Assert.NotNull(result);
        Assert.Equal(withoutDelay!.DecayedBy, result.DecayedBy);
        Assert.Empty(reported);
    }

    [Fact]
    public async Task NoSensitivityNoDiaNoRate_WithCarbsAndABolus_ListsOnlyTheRate_AsyncPath()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();

        var result = await CalculatorAcrossTime(null, _ => CarbRatio, _ => null, sensitivityValue: null)
            .FromCarbIntakesAsync(CarbsAt(Now - 30 * Minute, 40), UncurvedBolus, null, PumpSuspensions.None, Now, reported.Add);

        Assert.Null(result);
        Assert.Equal([MissingTherapySetting.AbsorptionRate], Assert.Single(reported));
    }

    [Fact]
    public void NoSensitivityNoDiaNoRate_WithCarbsAndABolus_ListsOnlyTheRate_SnapshotPath()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        var snapshot = new TherapySnapshot(
            null, null, null, null, 0, sensitivityEntries: null,
            carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = CarbRatio }]);

        var result = _calculator.FromCarbIntakes(
            CarbsAt(Now - 30 * Minute, 40), UncurvedBolus, null, snapshot, (_, _) => DefaultBasalRate, Now, reported.Add);

        Assert.Null(result);
        Assert.Equal([MissingTherapySetting.AbsorptionRate], Assert.Single(reported));
    }

    [Fact]
    public async Task SensitivityKnownAtTheCarbButNotLater_SkipsTheDelay_AndCobStaysKnown_AsyncPath()
    {
        var carbs = CarbsAt(Now - 45 * Minute, 50);
        CobCalculator WithActivity(Func<long, IobResult> total)
        {
            var iob = new Mock<IIobCalculator>();
            iob.Setup(i => i.CalculateTotalAsync(
                    It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(),
                    It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((List<Bolus> _, List<TempBasal>? _, PumpSuspensions _, long t, long? _, bool _, CancellationToken _) => total(t));
            return new CobCalculator(
                iob.Object,
                Mock.Of<ISensitivityResolver>(r => r.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(DefaultSensitivity)),
                Mock.Of<ICarbRatioResolver>(r => r.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(CarbRatio)),
                Mock.Of<ITherapySettingsResolver>(r => r.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(CarbAbsorptionRate)),
                Mock.Of<IApsSnapshotRepository>());
        }

        var delayed = await WithActivity(_ => new IobResult { Iob = 0, Activity = 1.0 })
            .FromCarbIntakesAsync(carbs, null, null, PumpSuspensions.None, Now);
        var noDelay = await WithActivity(_ => new IobResult { Iob = 0, Activity = 0.0 })
            .FromCarbIntakesAsync(carbs, null, null, PumpSuspensions.None, Now);
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        var unknownLater = await WithActivity(t => new IobResult { Iob = 0, Activity = t > Now ? null : 1.0 })
            .FromCarbIntakesAsync(carbs, null, null, PumpSuspensions.None, Now, reported.Add);

        Assert.True(delayed!.DecayedBy > noDelay!.DecayedBy, "sanity: a known activity delays the carbs");
        Assert.NotNull(unknownLater);
        Assert.Equal(noDelay.DecayedBy, unknownLater.DecayedBy);
        Assert.Empty(reported);
    }

    [Fact]
    public void SensitivityKnownAtTheCarbButNotLater_SkipsTheDelay_AndCobStaysKnown_SnapshotPath()
    {
        List<CarbIntake> carbs = [.. CarbsAt(Now - 130 * Minute, 20), .. CarbsAt(Now - 75 * Minute, 50)];
        List<Bolus> boluses = [BolusAt(Now - 125 * Minute, 3.0)];
        TherapySnapshot SnapshotWith(int unsetFromSeconds) => new(
            DefaultDIA, CarbAbsorptionRate, null, null, 0,
            sensitivityEntries:
            [
                new ScheduleEntry { TimeAsSeconds = 0, Value = DefaultSensitivity },
                new ScheduleEntry { TimeAsSeconds = unsetFromSeconds, Value = 0 },
            ],
            carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = CarbRatio }]);
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();

        var delayed = _calculator.FromCarbIntakes(
            carbs, boluses, null, SnapshotWith(23 * 3600), (_, _) => DefaultBasalRate, Now);
        var secondCarbOwnSensitivityUnset = _calculator.FromCarbIntakes(
            carbs, boluses, null, SnapshotWith(13 * 3600 + 54 * 60), (_, _) => DefaultBasalRate, Now);
        var unknownLater = _calculator.FromCarbIntakes(
            carbs, boluses, null, SnapshotWith(15 * 3600), (_, _) => DefaultBasalRate, Now, reported.Add);

        Assert.True(delayed!.DecayedBy > secondCarbOwnSensitivityUnset!.DecayedBy, "sanity: the second carb is delayed when its sensitivity is known throughout");
        Assert.NotNull(unknownLater);
        Assert.Equal(secondCarbOwnSensitivityUnset.DecayedBy, unknownLater.DecayedBy);
        Assert.Equal(secondCarbOwnSensitivityUnset.Cob, unknownLater.Cob, 9);
        Assert.Empty(reported);
    }

    #endregion

    #region Why COB is unknown

    private static readonly List<Bolus> UncurvedBolus = [BolusAt(Now - 30 * Minute, 3.0)];

    private const MissingTherapySetting Iat = MissingTherapySetting.InsulinActionTime;
    private const MissingTherapySetting Ratio = MissingTherapySetting.CarbRatio;
    private const MissingTherapySetting Rate = MissingTherapySetting.AbsorptionRate;

    private static TherapySnapshot SnapshotOf(double? dia, double? carbsPerHour, double? carbRatio) => new(
        dia: dia,
        carbsPerHour: carbsPerHour,
        timezone: null,
        ccpPercentage: null,
        ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = DefaultSensitivity }],
        carbRatioEntries: carbRatio is { } ratio ? [new ScheduleEntry { TimeAsSeconds = 0, Value = ratio }] : null);

    [Theory]
    [InlineData(3.0, 18.0, null, false, new[] { Rate })]
    [InlineData(3.0, null, 30.0, false, new[] { Ratio })]
    [InlineData(null, 18.0, 30.0, true, new[] { Iat })]
    [InlineData(3.0, null, null, false, new[] { Ratio, Rate })]
    [InlineData(null, null, 30.0, true, new[] { Iat, Ratio })]
    [InlineData(null, 18.0, null, true, new[] { Iat, Rate })]
    [InlineData(null, null, null, true, new[] { Iat, Ratio, Rate })]
    public async Task AnUnknownCob_ListsEverySettingItLacked_AsyncPath(
        double? dia, double? carbRatio, double? carbsHr, bool withUncurvedBolus, MissingTherapySetting[] expected)
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        var boluses = withUncurvedBolus ? UncurvedBolus : [];

        var result = await CalculatorWith(dia, carbRatio, carbsHr).CalculateTotalAsync(
            CarbsAt(Now - 30 * Minute, 40), boluses, null, PumpSuspensions.None, Now, onUnknown: reported.Add);

        Assert.Null(result);
        Assert.Equal(expected, Assert.Single(reported));
    }

    /// <summary>
    /// The first carb is read under the profile in force before the switch, the second under the one
    /// after it, so a setting the new profile lacks is reported even though the first carb had it, and
    /// a setting each carb lacks in turn is reported with the other.
    /// </summary>
    [Theory]
    [InlineData(18.0, 30.0, 18.0, null, new[] { Rate })]
    [InlineData(18.0, 30.0, null, 30.0, new[] { Ratio })]
    [InlineData(null, 30.0, 18.0, null, new[] { Ratio, Rate })]
    public async Task TwoCarbsAcrossAProfileSwitch_ListEveryGapEitherMet(
        double? ratioBefore, double? rateBefore, double? ratioAfter, double? rateAfter, MissingTherapySetting[] expected)
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        var switchAt = Now - 40 * Minute;
        List<CarbIntake> carbs = [.. CarbsAt(Now - 60 * Minute, 40), .. CarbsAt(Now - 20 * Minute, 40)];

        var result = await CalculatorAcrossTime(
                DefaultDIA, t => t < switchAt ? ratioBefore : ratioAfter, t => t < switchAt ? rateBefore : rateAfter)
            .CalculateTotalAsync(carbs, [], null, PumpSuspensions.None, Now, onUnknown: reported.Add);

        Assert.Null(result);
        Assert.Equal(expected, Assert.Single(reported));
    }

    [Fact]
    public async Task ACarbsOwnAbsorptionTime_WithNoRateSet_LeavesCobUnknown()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();
        List<CarbIntake> carbs =
        [
            new()
            {
                Carbs = 40,
                AbsorptionTime = 180,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - 30 * Minute).UtcDateTime,
            },
        ];

        var live = await CalculatorWith(DefaultDIA, CarbRatio, null).CalculateTotalAsync(
            carbs, [], null, PumpSuspensions.None, Now, onUnknown: reported.Add);
        var chart = _calculator.FromCarbIntakes(
            carbs, [], null, SnapshotOf(DefaultDIA, null, CarbRatio), (_, _) => DefaultBasalRate, Now, reported.Add);

        Assert.Null(live);
        Assert.Null(chart);
        Assert.All(reported, missing => Assert.Equal([Rate], missing));
        Assert.Equal(2, reported.Count);
    }

    [Fact]
    public async Task AKnownCob_ReportsNothing_AsyncPath()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();

        var result = await CalculatorWithDia(3.0).CalculateTotalAsync(
            CarbsAt(Now - 30 * Minute, 40), [], null, PumpSuspensions.None, Now, onUnknown: reported.Add);

        Assert.NotNull(result);
        Assert.Empty(reported);
    }

    [Theory]
    [InlineData(3.0, null, 18.0, false, new[] { Rate })]
    [InlineData(3.0, 30.0, null, false, new[] { Ratio })]
    [InlineData(null, 30.0, 18.0, true, new[] { Iat })]
    [InlineData(3.0, null, null, false, new[] { Ratio, Rate })]
    [InlineData(null, null, null, true, new[] { Iat, Ratio, Rate })]
    public void AnUnknownCob_ListsEverySettingItLacked_SnapshotPath(
        double? dia, double? carbsHr, double? carbRatio, bool withUncurvedBolus, MissingTherapySetting[] expected)
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();

        var result = _calculator.FromCarbIntakes(
            CarbsAt(Now - 30 * Minute, 40), withUncurvedBolus ? UncurvedBolus : [], null,
            SnapshotOf(dia, carbsHr, carbRatio), (_, _) => DefaultBasalRate, Now, reported.Add);

        Assert.Null(result);
        Assert.Equal(expected, Assert.Single(reported));
    }

    [Fact]
    public void AKnownCob_ReportsNothing_SnapshotPath()
    {
        var reported = new List<IReadOnlyList<MissingTherapySetting>>();

        var result = _calculator.FromCarbIntakes(
            CarbsAt(Now - 30 * Minute, 40), [], null, SnapshotWith(CarbAbsorptionRate, CarbRatio),
            (_, _) => DefaultBasalRate, Now, reported.Add);

        Assert.NotNull(result);
        Assert.Empty(reported);
    }

    #endregion

    [Theory]
    [InlineData(3e9)]
    [InlineData(1e300)]
    [InlineData(double.PositiveInfinity)]
    public async Task CarbsNobodyCanEat_LeaveCobUnknown_OnceTheyAreOnBoard(double carbs)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        CarbIntake At(int minutesAgo, double grams) => new()
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - minutesAgo * 60_000L).UtcDateTime,
            Carbs = grams,
        };

        (await _calculator.CalculateFromTreatmentsAsync([At(30, carbs), At(20, 40)], null, null, PumpSuspensions.None, now)).Should().BeNull();
        _calculator.FromCarbIntakes([At(30, carbs), At(20, 40)], null, null, MatchingSnapshot(), (_, _) => DefaultBasalRate, now).Should().BeNull();
        (await _calculator.CalculateFromTreatmentsAsync([At(-5, carbs), At(20, 40)], null, null, PumpSuspensions.None, now))!.Cob.Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData(1e-300)]
    [InlineData(1e-9)]
    public void AnAbsorptionRateNearZero_DecaysWithoutEnd(double rate)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var snapshot = new TherapySnapshot(
            dia: DefaultDIA, carbsPerHour: rate, timezone: null, ccpPercentage: null, ccpTimeshiftMs: 0, sensitivityEntries: null,
            carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = CarbRatio }]);
        var carbs = new CarbIntake { Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - 30 * 60_000L).UtcDateTime, Carbs = 40 };

        _calculator.FromCarbIntakes([carbs], null, null, snapshot, (_, _) => DefaultBasalRate, now)!.Cob.Should().BeInRange(0, 40);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    [InlineData(-2880)]
    [InlineData(-60)]
    [InlineData(2881)]
    public async Task AnAbsorptionTimeNoMealHas_ReadsAsNotSet(int minutes)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        CarbIntake At(int minutesAgo, int? absorption) => new()
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(now - minutesAgo * 60_000L).UtcDateTime,
            Carbs = 40,
            AbsorptionTime = absorption,
        };
        async Task<double> CobWith(int? absorption) =>
            (await _calculator.CalculateFromTreatmentsAsync([At(40, null), At(20, absorption)], null, null, PumpSuspensions.None, now))!.Cob;

        (await CobWith(minutes)).Should().Be(await CobWith(null)).And.BeGreaterThan(0);
    }
}
