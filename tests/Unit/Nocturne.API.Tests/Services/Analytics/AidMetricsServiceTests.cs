using FluentAssertions;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.AidDetection;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Analytics;

public class AidMetricsServiceTests
{
    [Fact]
    public void AidSystemMetrics_ShouldHaveAllExpectedProperties()
    {
        var metrics = new AidSystemMetrics
        {
            CgmDeviceNames = "Dexcom G7",
            PumpDeviceNames = "Omnipod 5",
            PumpUsePercent = 88.0,
            AidActivePercent = 82.0,
            CgmActivePercent = 93.0,
            TargetLow = 70,
            TargetHigh = 180,
            SiteChangeCount = 4,
            Segments = []
        };

        metrics.CgmDeviceNames.Should().Be("Dexcom G7");
        metrics.PumpDeviceNames.Should().Be("Omnipod 5");
        metrics.PumpUsePercent.Should().Be(88.0);
        metrics.AidActivePercent.Should().Be(82.0);
        metrics.CgmActivePercent.Should().Be(93.0);
        metrics.TargetLow.Should().Be(70);
        metrics.TargetHigh.Should().Be(180);
        metrics.SiteChangeCount.Should().Be(4);
        metrics.Segments.Should().BeEmpty();
    }

    [Fact]
    public void AidTimeSegment_ShouldTrackAlgorithmAndMetrics()
    {
        var segment = new AidTimeSegment
        {
            Algorithm = AidAlgorithm.Trio,
            StartDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            DurationHours = 12.0,
            Metrics = new AidSegmentMetrics
            {
                AidActivePercent = 95.0,
                PumpUsePercent = 100.0,
                LoopCycleCount = 144,
                EnactedCount = 137
            }
        };

        segment.Algorithm.Should().Be(AidAlgorithm.Trio);
        segment.DurationHours.Should().Be(12.0);
        segment.Metrics.AidActivePercent.Should().Be(95.0);
        segment.Metrics.EnactedCount.Should().Be(137);
    }

    [Fact]
    public void DeviceSegmentInput_ShouldMapDeviceToTimeWindow()
    {
        var input = new DeviceSegmentInput
        {
            Algorithm = AidAlgorithm.ControlIQ,
            StartDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2024, 1, 7, 23, 59, 59, DateTimeKind.Utc),
        };

        input.Algorithm.Should().Be(AidAlgorithm.ControlIQ);
    }

    [Fact]
    public void ApsSnapshotStrategy_AllEnacted_Returns100Percent()
    {
        var strategy = new ApsSnapshotStrategy();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 1, 1, 0, 0, DateTimeKind.Utc);

        var snapshots = Enumerable.Range(0, 12).Select(i => new ApsLoopCycle
        {
            Timestamp = start.AddMinutes(i * 5),
            Enacted = true,
            AidAlgorithm = AidAlgorithm.Trio
        }).ToList();

        var context = new AidDetectionContext
        {
            Algorithm = AidAlgorithm.Trio,
            StartDate = start,
            EndDate = end,
            LoopCycles = snapshots
        };

        var metrics = strategy.CalculateMetrics(context);
        metrics.AidActivePercent.Should().Be(100.0);
        metrics.PumpUsePercent.Should().Be(100.0);
        metrics.LoopCycleCount.Should().Be(12);
        metrics.EnactedCount.Should().Be(12);
    }

    [Fact]
    public void ApsSnapshotStrategy_HalfEnacted_Returns50Percent()
    {
        var strategy = new ApsSnapshotStrategy();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 1, 1, 0, 0, DateTimeKind.Utc);

        var snapshots = Enumerable.Range(0, 12).Select(i => new ApsLoopCycle
        {
            Timestamp = start.AddMinutes(i * 5),
            Enacted = i % 2 == 0,
            AidAlgorithm = AidAlgorithm.Loop
        }).ToList();

        var context = new AidDetectionContext
        {
            Algorithm = AidAlgorithm.Loop,
            StartDate = start,
            EndDate = end,
            LoopCycles = snapshots
        };

        var metrics = strategy.CalculateMetrics(context);
        metrics.AidActivePercent.Should().Be(50.0);
        metrics.PumpUsePercent.Should().Be(100.0);
        metrics.LoopCycleCount.Should().Be(12);
        metrics.EnactedCount.Should().Be(6);
    }

    private static AidSegmentMetrics ApsMetrics(DateTime start, DateTime end, IEnumerable<ApsLoopCycle> snapshots) =>
        new ApsSnapshotStrategy().CalculateMetrics(new AidDetectionContext
        {
            Algorithm = AidAlgorithm.Trio,
            StartDate = start,
            EndDate = end,
            LoopCycles = snapshots.ToList()
        });

    private static IEnumerable<ApsLoopCycle> Cycles(DateTime start, TimeSpan cadence, int count, bool enacted = true) =>
        Enumerable.Range(0, count).Select(i => new ApsLoopCycle
        {
            Timestamp = start + cadence * i,
            Enacted = enacted,
            AidAlgorithm = AidAlgorithm.Trio
        });

    [Fact]
    public void ApsSnapshotStrategy_EveryCycleUploadedTwiceThirtySecondsApart_CoversHalfADayOnce()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var halfDay = Cycles(start, TimeSpan.FromMinutes(5), 144);
        var repeats = Cycles(start.AddSeconds(30), TimeSpan.FromMinutes(5), 144);

        var metrics = ApsMetrics(start, start.AddDays(1), halfDay.Concat(repeats));

        // The last repeat carries the covered time thirty seconds past twelve hours.
        var covered = 720.5 / 1440 * 100;
        metrics.AidActivePercent.Should().BeApproximately(covered, 0.001);
        metrics.PumpUsePercent.Should().BeApproximately(covered, 0.001);
        metrics.LoopCycleCount.Should().Be(288);
    }

    [Fact]
    public void ApsSnapshotStrategy_OneMinuteCadence_CreditsEachCycleOneMinute()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var metrics = ApsMetrics(start, start.AddDays(1), Cycles(start, TimeSpan.FromMinutes(1), 720));

        metrics.AidActivePercent.Should().BeApproximately((719 + 5) / 1440.0 * 100, 0.001);
    }

    [Fact]
    public void ApsSnapshotStrategy_ThirtyNineHourGap_IsNotCredited()
    {
        // Two days with dense one-minute looping for nine hours, then nothing for thirty-nine:
        // enough cycles to fill the window at five minutes each, but under a fifth of it covered.
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var metrics = ApsMetrics(start, start.AddDays(2), Cycles(start, TimeSpan.FromMinutes(1), 540));

        metrics.AidActivePercent.Should().BeApproximately((539 + 5) / 2880.0 * 100, 0.001);
        metrics.PumpUsePercent.Should().BeApproximately((539 + 5) / 2880.0 * 100, 0.001);
    }

    [Fact]
    public void ApsSnapshotStrategy_UnenactedCycleCutsShortTheEnactedOneBeforeIt()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var snapshots = new[]
        {
            new ApsLoopCycle { Timestamp = start, Enacted = true },
            new ApsLoopCycle { Timestamp = start.AddMinutes(1), Enacted = false },
        };

        var metrics = ApsMetrics(start, start.AddMinutes(10), snapshots);

        metrics.AidActivePercent.Should().BeApproximately(10.0, 0.001);
        metrics.PumpUsePercent.Should().BeApproximately(60.0, 0.001);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApsSnapshotStrategy_EnactedAndUnenactedCopiesOfOneCycle_CreditTheEnactedOneInEitherOrder(bool enactedFirst)
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var enacted = new ApsLoopCycle { Timestamp = start, Enacted = true };
        var unenacted = new ApsLoopCycle { Timestamp = start, Enacted = false };

        var metrics = ApsMetrics(
            start,
            start.AddMinutes(10),
            enactedFirst ? [enacted, unenacted] : [unenacted, enacted]);

        metrics.AidActivePercent.Should().BeApproximately(50.0, 0.001);
        metrics.PumpUsePercent.Should().BeApproximately(50.0, 0.001);
    }

    [Fact]
    public void ApsSnapshotStrategy_LoopCyclesStampedOpenLoop_AreNotActive()
    {
        // Loop reports every cycle enacted, in open loop too: an hour open, then an hour closed.
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cycles = Enumerable.Range(0, 24).Select(i => new ApsLoopCycle
        {
            Timestamp = start.AddMinutes(5 * i),
            Enacted = true,
            AidAlgorithm = AidAlgorithm.Loop,
            ClosedLoop = i >= 12,
        });

        var metrics = ApsMetrics(start, start.AddHours(2), cycles);

        metrics.AidActivePercent.Should().BeApproximately(50.0, 0.001);
        metrics.PumpUsePercent.Should().BeApproximately(100.0, 0.001);
        metrics.EnactedCount.Should().Be(24);
        metrics.ClosedLoopCount.Should().Be(12);
    }

    [Theory]
    [InlineData(AidAlgorithm.Loop)]
    [InlineData(AidAlgorithm.Trio)]
    public void ApsSnapshotStrategy_CyclesWithNoClosedLoopStamp_CountWhenEnacted(AidAlgorithm algorithm)
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cycles = Enumerable.Range(0, 12).Select(i => new ApsLoopCycle
        {
            Timestamp = start.AddMinutes(5 * i),
            Enacted = i % 2 == 0,
            AidAlgorithm = algorithm,
        });

        var metrics = ApsMetrics(start, start.AddHours(1), cycles);

        metrics.AidActivePercent.Should().BeApproximately(50.0, 0.001);
        metrics.EnactedCount.Should().Be(6);
        metrics.ClosedLoopCount.Should().Be(6);
    }

    [Fact]
    public void ApsSnapshotStrategy_LastCycleRunsNoFurtherThanTheWindow()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var metrics = ApsMetrics(start, start.AddMinutes(2), Cycles(start, TimeSpan.FromMinutes(5), 1));

        metrics.AidActivePercent.Should().BeApproximately(100.0, 0.001);
    }

    [Fact]
    public void ApsSnapshotStrategy_NoSnapshots_ReturnsNulls()
    {
        var strategy = new ApsSnapshotStrategy();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 1, 1, 0, 0, DateTimeKind.Utc);

        var context = new AidDetectionContext
        {
            Algorithm = AidAlgorithm.Trio,
            StartDate = start,
            EndDate = end,
            LoopCycles = []
        };

        var metrics = strategy.CalculateMetrics(context);
        metrics.AidActivePercent.Should().BeNull();
        metrics.PumpUsePercent.Should().BeNull();
        metrics.LoopCycleCount.Should().BeNull();
        metrics.EnactedCount.Should().BeNull();
    }

    [Fact]
    public void TbrBasedStrategy_AlgorithmTbrs_CalculatesPercent()
    {
        var strategy = new TbrBasedStrategy();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 1, 1, 0, 0, DateTimeKind.Utc);

        var tempBasals = new List<TempBasal>
        {
            new() { StartTimestamp = start, EndTimestamp = start.AddMinutes(30), Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
            new() { StartTimestamp = start.AddMinutes(30), EndTimestamp = end, Origin = TempBasalOrigin.Scheduled, Rate = 1.0 },
        };

        var context = new AidDetectionContext
        {
            Algorithm = AidAlgorithm.ControlIQ,
            StartDate = start,
            EndDate = end,
            TempBasals = tempBasals
        };

        var metrics = strategy.CalculateMetrics(context);
        metrics.AidActivePercent.Should().Be(50.0);
        metrics.PumpUsePercent.Should().Be(100.0);
        metrics.LoopCycleCount.Should().BeNull();
        metrics.EnactedCount.Should().BeNull();
    }

    [Fact]
    public void TbrBasedStrategy_EachTempBasalEndsWhereTheNextStarts()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddHours(1);

        var tempBasals = new List<TempBasal>
        {
            new() { StartTimestamp = start, EndTimestamp = start.AddMinutes(30), Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
            new() { StartTimestamp = start.AddMinutes(10), EndTimestamp = start.AddMinutes(40), Origin = TempBasalOrigin.Algorithm, Rate = 0.6 },
            new() { StartTimestamp = start.AddMinutes(15), EndTimestamp = start.AddMinutes(20), Origin = TempBasalOrigin.Algorithm, Rate = 0.7 },
            new() { StartTimestamp = start.AddMinutes(35), EndTimestamp = start.AddMinutes(50), Origin = TempBasalOrigin.Manual, Rate = 1.0 },
        };

        var metrics = new TbrBasedStrategy().CalculateMetrics(new AidDetectionContext
        {
            Algorithm = AidAlgorithm.ControlIQ,
            StartDate = start,
            EndDate = end,
            TempBasals = tempBasals
        });

        metrics.AidActivePercent.Should().BeApproximately(20 / 60.0 * 100, 0.001);
        metrics.PumpUsePercent.Should().BeApproximately(35 / 60.0 * 100, 0.001);
    }

    private static AidSegmentMetrics TbrMetrics(DateTime start, DateTime end, params TempBasal[] tempBasals) =>
        new TbrBasedStrategy().CalculateMetrics(new AidDetectionContext
        {
            Algorithm = AidAlgorithm.ControlIQ,
            StartDate = start,
            EndDate = end,
            TempBasals = tempBasals
        });

    [Theory]
    [InlineData(TempBasalOrigin.ExtendedBolus)]
    [InlineData(TempBasalOrigin.Superbolus)]
    public void TbrBasedStrategy_AnExtendedBolusAndASuperbolusAreNoAlgorithmActivity(TempBasalOrigin origin)
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var metrics = TbrMetrics(start, start.AddHours(1),
            new TempBasal { StartTimestamp = start, EndTimestamp = start.AddMinutes(20), Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
            new TempBasal { StartTimestamp = start.AddMinutes(20), EndTimestamp = start.AddMinutes(60), Origin = origin, Rate = 2.0 });

        metrics.AidActivePercent.Should().BeApproximately(20 / 60.0 * 100, 0.001);
    }

    [Fact]
    public void TbrBasedStrategy_LongTempReplacedEarly_CountsOnlyTheTimeItRan()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var metrics = TbrMetrics(start, start.AddHours(2),
            new TempBasal { StartTimestamp = start, EndTimestamp = start.AddHours(2), Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
            new TempBasal { StartTimestamp = start.AddMinutes(30), EndTimestamp = start.AddMinutes(30), Origin = TempBasalOrigin.Algorithm, Rate = 0 });

        metrics.AidActivePercent.Should().BeApproximately(30 / 120.0 * 100, 0.001);
        metrics.PumpUsePercent.Should().BeApproximately(30 / 120.0 * 100, 0.001);
    }

    [Fact]
    public void TbrBasedStrategy_OpenTempFollowedByLaterRecord_RunsToIt()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var metrics = TbrMetrics(start, start.AddHours(1),
            new TempBasal { StartTimestamp = start, EndTimestamp = null, Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
            new TempBasal { StartTimestamp = start.AddMinutes(20), EndTimestamp = start.AddMinutes(30), Origin = TempBasalOrigin.Manual, Rate = 1.0 });

        metrics.AidActivePercent.Should().BeApproximately(20 / 60.0 * 100, 0.001);
        metrics.PumpUsePercent.Should().BeApproximately(30 / 60.0 * 100, 0.001);
    }

    [Fact]
    public void TbrBasedStrategy_OnlyAnOpenTempThatEndedBeforeTheWindow_ReturnsNulls()
    {
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var windowStart = start.AddHours(3);

        var metrics = TbrMetrics(windowStart, windowStart.AddHours(1),
            new TempBasal { StartTimestamp = start, EndTimestamp = null, Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
            new TempBasal { StartTimestamp = start.AddHours(1), EndTimestamp = start.AddHours(1), Origin = TempBasalOrigin.Algorithm, Rate = 0 });

        metrics.AidActivePercent.Should().BeNull();
        metrics.PumpUsePercent.Should().BeNull();
    }

    [Fact]
    public void TbrBasedStrategy_NoTempBasals_ReturnsNulls()
    {
        var strategy = new TbrBasedStrategy();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 1, 1, 0, 0, DateTimeKind.Utc);

        var context = new AidDetectionContext
        {
            Algorithm = AidAlgorithm.ControlIQ,
            StartDate = start,
            EndDate = end,
            TempBasals = []
        };

        var metrics = strategy.CalculateMetrics(context);
        metrics.AidActivePercent.Should().BeNull();
        metrics.PumpUsePercent.Should().BeNull();
    }

    [Fact]
    public void NoAidStrategy_AlwaysReturnsNulls()
    {
        var strategy = new NoAidStrategy();
        var context = new AidDetectionContext
        {
            Algorithm = AidAlgorithm.None,
            StartDate = DateTime.UtcNow,
            EndDate = DateTime.UtcNow.AddHours(1)
        };

        var metrics = strategy.CalculateMetrics(context);
        metrics.AidActivePercent.Should().BeNull();
        metrics.PumpUsePercent.Should().BeNull();
        metrics.LoopCycleCount.Should().BeNull();
        metrics.EnactedCount.Should().BeNull();
    }

    [Fact]
    public void ApsSnapshotStrategy_SupportsOpenSourceAlgorithms()
    {
        var strategy = new ApsSnapshotStrategy();
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.OpenAps);
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.AndroidAps);
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.Loop);
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.Trio);
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.IAPS);
    }

    [Fact]
    public void TbrBasedStrategy_SupportsCommercialAlgorithms()
    {
        var strategy = new TbrBasedStrategy();
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.ControlIQ);
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.CamAPSFX);
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.Omnipod5Algorithm);
        strategy.SupportedAlgorithms.Should().Contain(AidAlgorithm.MedtronicSmartGuard);
    }

    // --- AidMetricsService tests ---

    private static AidMetricsService CreateService()
    {
        var strategies = new IAidDetectionStrategy[]
        {
            new ApsSnapshotStrategy(),
            new TbrBasedStrategy(),
            new NoAidStrategy(),
        };
        return new AidMetricsService(strategies);
    }

    [Fact]
    public void Calculate_SingleTrioDevice_AllEnacted_Returns100Percent()
    {
        var service = CreateService();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc); // 24 hours

        var segments = new List<DeviceSegmentInput>
        {
            new() { Algorithm = AidAlgorithm.Trio, StartDate = start, EndDate = end }
        };

        // 288 snapshots = 24 hours * 12 per hour, all enacted
        var snapshots = Enumerable.Range(0, 288).Select(i => new ApsLoopCycle
        {
            Timestamp = start.AddMinutes(i * 5),
            Enacted = true,
            AidAlgorithm = AidAlgorithm.Trio
        }).ToList();

        var result = service.Calculate(segments, snapshots, [], 3, "Dexcom G7", "Omnipod 5", 93.0, 70, 180, start, end);

        result.AidActivePercent.Should().Be(100.0);
        result.PumpUsePercent.Should().Be(100.0);
        result.CgmDeviceNames.Should().Be("Dexcom G7");
        result.PumpDeviceNames.Should().Be("Omnipod 5");
        result.CgmActivePercent.Should().Be(93.0);
        result.TargetLow.Should().Be(70);
        result.TargetHigh.Should().Be(180);
        result.SiteChangeCount.Should().Be(3);
        result.Segments.Should().HaveCount(1);
    }

    [Fact]
    public void Calculate_RecordBeforeTheSegmentEndsATempRunningIntoIt_CountsOnlyTheTimeItRan()
    {
        var service = CreateService();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var segStart = start.AddHours(1);
        var segEnd = start.AddHours(2);

        var segments = new List<DeviceSegmentInput>
        {
            new() { Algorithm = AidAlgorithm.ControlIQ, StartDate = segStart, EndDate = segEnd }
        };
        var tempBasals = new List<TempBasal>
        {
            new() { StartTimestamp = start, EndTimestamp = start.AddHours(3), Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
            new() { StartTimestamp = start.AddMinutes(50), EndTimestamp = start.AddMinutes(50), Origin = TempBasalOrigin.Algorithm, Rate = 0 },
            new() { StartTimestamp = segStart.AddMinutes(30), EndTimestamp = segStart.AddMinutes(45), Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
        };

        var result = service.Calculate(segments, [], tempBasals, 0, null, null, null, 70, 180, segStart, segEnd);

        result.AidActivePercent.Should().Be(25.0);
        result.PumpUsePercent.Should().Be(25.0);
    }

    [Fact]
    public void Calculate_TwoDevices_TimeWeightedAverage()
    {
        var service = CreateService();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var mid = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        var segments = new List<DeviceSegmentInput>
        {
            new() { Algorithm = AidAlgorithm.Trio, StartDate = start, EndDate = mid },
            new() { Algorithm = AidAlgorithm.None, StartDate = mid, EndDate = end },
        };

        // 144 snapshots for first 12 hours, all enacted
        var snapshots = Enumerable.Range(0, 144).Select(i => new ApsLoopCycle
        {
            Timestamp = start.AddMinutes(i * 5),
            Enacted = true,
            AidAlgorithm = AidAlgorithm.Trio
        }).ToList();

        var result = service.Calculate(segments, snapshots, [], 0, null, null, null, null, null, start, end);

        // Trio: 12h at 100% AID, NoAid: 12h at null AID
        // Time-weighted: 100 * 12 / 12 = 100 (only counted segments with data)
        // Wait - NoAid returns null, so only Trio's 12 hours count for weighting
        result.AidActivePercent.Should().Be(100.0);
        result.Segments.Should().HaveCount(2);
    }

    [Fact]
    public void Calculate_NoDeviceSegments_ReturnsPassthroughOnly()
    {
        var service = CreateService();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        var result = service.Calculate([], [], [], 2, "Dexcom G7", "Omnipod 5", 93.0, 70, 180, start, end);

        result.AidActivePercent.Should().BeNull();
        result.PumpUsePercent.Should().BeNull();
        result.CgmDeviceNames.Should().Be("Dexcom G7");
        result.PumpDeviceNames.Should().Be("Omnipod 5");
        result.CgmActivePercent.Should().Be(93.0);
        result.TargetLow.Should().Be(70);
        result.TargetHigh.Should().Be(180);
        result.SiteChangeCount.Should().Be(2);
        result.Segments.Should().BeEmpty();
    }

    [Fact]
    public void Calculate_SegmentClampedToReportBounds()
    {
        var service = CreateService();
        var start = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        // Device segment extends beyond report bounds
        var segments = new List<DeviceSegmentInput>
        {
            new()
            {
                Algorithm = AidAlgorithm.Trio,
                StartDate = new DateTime(2023, 12, 31, 0, 0, 0, DateTimeKind.Utc),
                EndDate = new DateTime(2024, 1, 3, 0, 0, 0, DateTimeKind.Utc),
            }
        };

        // 288 snapshots within report bounds
        var snapshots = Enumerable.Range(0, 288).Select(i => new ApsLoopCycle
        {
            Timestamp = start.AddMinutes(i * 5),
            Enacted = true,
            AidAlgorithm = AidAlgorithm.Trio
        }).ToList();

        var result = service.Calculate(segments, snapshots, [], 0, null, null, null, null, null, start, end);

        // Segment should be clamped to report bounds
        result.Segments.Should().HaveCount(1);
        result.Segments[0].StartDate.Should().Be(start);
        result.Segments[0].EndDate.Should().Be(end);
        result.Segments[0].DurationHours.Should().Be(24.0);
    }
}
