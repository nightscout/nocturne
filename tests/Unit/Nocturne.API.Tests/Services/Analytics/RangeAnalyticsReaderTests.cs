using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class RangeAnalyticsReaderTests
{
    private static readonly DateTime Start = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddDays(7);
    private static readonly long EndMills = new DateTimeOffset(End, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly TenantClock Utc = new(TimeZoneInfo.Utc, null);

    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IBasalInjectionRepository> _injections = new();
    private readonly Mock<IStateSpanRepository> _stateSpans = MockStateSpans.Empty();
    private readonly Mock<IPumpSnapshotRepository> _pumpSnapshots = new();
    private readonly Mock<ITherapySettingsResolver> _therapy = new();
    private readonly Mock<IBasalSegmentService> _schedule = MockBasalSegments.None();
    private readonly Mock<ITargetRangeResolver> _targetRanges = new();
    private readonly RangeAnalyticsReader _reader;
    private readonly InsulinDeliveryReader _insulinDelivery;

    public RangeAnalyticsReaderTests()
    {
        _therapy
            .Setup(r => r.GetTimezoneAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync("UTC");
        var statistics = new StatisticsService(TimeProvider.System);
        _glucose
            .Setup(r => r.CountByPatientDeviceAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _insulinDelivery = new InsulinDeliveryReader(
            _boluses.Object,
            _carbs.Object,
            _tempBasals.Object,
            _injections.Object,
            _stateSpans.Object,
            _pumpSnapshots.Object,
            _schedule.Object, ExtendedBolusSchedules.Of(_schedule.Object),
            statistics,
            new CategoryReadContext(),
            TimeProvider.System);
        _reader = new RangeAnalyticsReader(
            _glucose.Object,
            _boluses.Object,
            _carbs.Object,
            Mock.Of<IPatientDeviceRepository>(),
            statistics,
            new TenantClockResolver(_therapy.Object, new CategoryReadContext(), new ShareClockDouble(_therapy.Object), Mock.Of<ILogger<TenantClockResolver>>()),
            _targetRanges.Object,
            _insulinDelivery,
            Mock.Of<ILogger<RangeAnalyticsReader>>());
    }

    [Fact]
    public async Task ReadWithInsulinDeliveryAsync_ReadsTheWindowsCarbsAndManualBolusesOnce()
    {
        await _reader.ReadWithInsulinDeliveryAsync(Start, End, DiabetesPopulation.Type1Adult, CancellationToken.None);

        VerifyCarbReads(Times.Once());
        VerifyBolusReads(BolusKind.Manual, Times.Once());
        VerifyBolusReads(BolusKind.Algorithm, Times.Once());
    }

    [Fact]
    public async Task ARunningExtendedBolus_CountsInEveryTotalWithWhatItHasGiven()
    {
        Bolus Running(BolusKind kind) => new()
        {
            Timestamp = DateTime.UtcNow.AddHours(-1),
            Insulin = 6,
            ImmediateInsulin = 2,
            BolusType = BolusType.Dual,
            Duration = 240,
            Kind = kind,
        };
        foreach (var kind in new[] { BolusKind.Manual, BolusKind.Algorithm })
            _boluses.Setup(r => r.GetAsync(
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), kind, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([Running(kind)]);

        var read = await _reader.ReadWithInsulinDeliveryAsync(
            DateTime.UtcNow.AddHours(-12), DateTime.UtcNow.AddHours(12), DiabetesPopulation.Type1Adult, CancellationToken.None);

        read.InsulinDelivery.TotalBolus.Should().BeApproximately(6, 0.02, "3 U of each");
        read.Analytics.Analysis.TreatmentSummary!.Totals.Insulin.Bolus.Should().BeApproximately(3, 0.02);
        (await _insulinDelivery.ReadAsync(DateTime.UtcNow.AddHours(-12), DateTime.UtcNow.AddHours(12), CancellationToken.None))
            .ManualBoluses.Should().ContainSingle()
            .Which.Should().Match<Bolus>(b => b.Insulin == 6 && b.Duration == 240, "a person can save the one the report opens");
    }

    [Fact]
    public async Task ReadAsync_ReadsTheWindowsCarbsAndManualBolusesOnce()
    {
        await _reader.ReadAsync(Start, End, DiabetesPopulation.Type1Adult, null, CancellationToken.None);

        VerifyCarbReads(Times.Once());
        VerifyBolusReads(BolusKind.Manual, Times.Once());
        VerifyBolusReads(BolusKind.Algorithm, Times.Never());
    }

    [Fact]
    public async Task InsulinDeliveryReadAsync_ReadsTheWindowsCarbsAndEachBolusKindOnce()
    {
        await _insulinDelivery.ReadAsync(Start, End, CancellationToken.None);

        VerifyCarbReads(Times.Once());
        VerifyBolusReads(BolusKind.Manual, Times.Once());
        VerifyBolusReads(BolusKind.Algorithm, Times.Once());
    }

    [Fact]
    public async Task ReadGlucoseAsync_ReadsTheCanonicalStreamUncapped_AndOneDevicesOwnSeriesWhole()
    {
        var device = Guid.NewGuid();

        await RangeAnalyticsReader.ReadGlucoseAsync(_glucose.Object, Start, End, CancellationToken.None);
        await RangeAnalyticsReader.ReadGlucoseAsync(_glucose.Object, Start, End, CancellationToken.None, device);

        _glucose.Verify(r => r.GetForAnalyticsAsync(
            Start, End, null, null, int.MaxValue, 0, false, null, null, It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical), Times.Once);
        _glucose.Verify(r => r.GetForAnalyticsAsync(
            Start, End, null, null, int.MaxValue, 0, false, null, null, It.IsAny<CancellationToken>(), device, GlucoseStreams.All), Times.Once);
    }

    [Fact]
    public void Analyse_WithoutTreatments_DiffersOnlyInTheTreatmentSummary()
    {
        var entries = Readings();
        List<Bolus> boluses = [new() { Timestamp = Start.AddHours(8), Insulin = 4 }];
        List<CarbIntake> carbs = [new() { Timestamp = Start.AddHours(8), Carbs = 45 }];

        var with = _reader.Analyse(entries, Start, End, DiabetesPopulation.Type1Adult, Utc, boluses, carbs);
        var without = _reader.Analyse(entries, Start, End, DiabetesPopulation.Type1Adult, Utc);

        with.TreatmentSummary.Should().NotBeNull();
        without.TreatmentSummary.Should().BeNull();
        without.Should().BeEquivalentTo(with, options => options
            .Excluding(a => a.TreatmentSummary)
            .Excluding(a => a.Time));
    }

    [Fact]
    public void Analyse_AnnotatesTheAnalysisFromTheClock()
    {
        var noZone = new TenantClock(null, TimeZoneUnavailableReason.NotConfigured);

        var analysis = _reader.Analyse(Readings(), Start, End, DiabetesPopulation.Type1Adult, noZone);

        analysis.TimeZoneUnavailableReason.Should().Be(TimeZoneUnavailableReason.NotConfigured);
        analysis.DataSufficiency.TotalDays.Should().Be(StatisticsService.WindowDays(Start, End, null));
    }

    [Fact]
    public async Task ReadPersonalRangeAsync_ReturnsTheScheduleAndTheTimeAgainstIt()
    {
        var schedule = Schedule(("00:00", 80, 160));
        _targetRanges
            .Setup(r => r.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(schedule);

        var read = await _reader.ReadPersonalRangeAsync(Readings(), TimeZoneInfo.Utc, End, CancellationToken.None);

        read!.Schedule.Should().BeSameAs(schedule);
        read.Time!.InRangePercent.Should().Be(100, "every reading is 120 mg/dL");
    }

    [Fact]
    public async Task ReadPersonalRangeAsync_WithNoScheduleEntries_ReturnsNull()
    {
        _targetRanges
            .Setup(r => r.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Schedule());

        (await _reader.ReadPersonalRangeAsync(Readings(), TimeZoneInfo.Utc, End, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ReadPersonalRangeAsync_WhenTheStoreFails_ReturnsNull()
    {
        _targetRanges
            .Setup(r => r.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection refused"));

        (await _reader.ReadPersonalRangeAsync(Readings(), TimeZoneInfo.Utc, End, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task ReadPersonalRangeAsync_WhenTheReadFailsAnotherWay_Throws(Type failure)
    {
        _targetRanges
            .Setup(r => r.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(failure)!);

        var read = () => _reader.ReadPersonalRangeAsync(Readings(), TimeZoneInfo.Utc, End, CancellationToken.None);

        (await read.Should().ThrowAsync<Exception>()).Which.Should().BeOfType(failure);
    }

    [Fact]
    public async Task ReadAsync_ReadsTheScheduleOnceAtTheWindowsEndForBothThePersonalRangeAndTheSteps()
    {
        var schedule = Schedule(("00:00", 100, 140), ("06:30", 80, 160), ("22:00", 100, 140));
        _targetRanges
            .Setup(r => r.FindPermanentScheduleAsync(EndMills, It.IsAny<CancellationToken>()))
            .ReturnsAsync(schedule);
        _glucose
            .Setup(r => r.GetForAnalyticsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Readings());

        var read = await _reader.ReadAsync(Start, End, DiabetesPopulation.Type1Adult, null, CancellationToken.None);

        read.PersonalRange!.Entries.Should().HaveCount(3);
        read.PersonalTargetSteps.Select(s => (s.StartSeconds, s.Low, s.High)).Should().Equal(
            (0, 100d, 140d), (6 * 3600 + 1800, 80d, 160d), (22 * 3600, 100d, 140d));
        _targetRanges.Verify(r => r.FindPermanentScheduleAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task ReadWithInsulinDeliveryAsync_ReadsTheScheduleAtTheWindowsEnd()
    {
        await _reader.ReadWithInsulinDeliveryAsync(Start, End, DiabetesPopulation.Type1Adult, CancellationToken.None);

        _targetRanges.Verify(r => r.FindPermanentScheduleAsync(EndMills, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task ReadAsync_WithNoTargetSchedule_ServesNoPersonalTarget()
    {
        var read = await _reader.ReadAsync(Start, End, DiabetesPopulation.Type1Adult, null, CancellationToken.None);

        read.PersonalTargetSteps.Should().BeEmpty();
        read.PersonalRange.Should().BeNull();
    }

    [Fact]
    public void PersonalTargetSteps_StartAtMidnightWithTheEarliestEntryWhenNoEntryStartsThere()
    {
        var steps = RangeAnalyticsReader.PersonalTargetSteps(Schedule(("06:00", 80, 160), ("22:00", 100, 140)), null);

        steps.Select(s => (s.StartSeconds, s.Low, s.High)).Should().Equal(
            (0, 80d, 160d), (6 * 3600, 80d, 160d), (22 * 3600, 100d, 140d));
    }

    [Fact]
    public void PersonalTargetSteps_WhenTheScheduleNeverLeavesTheConsensusRange_ServesNothing()
    {
        var consensus = new GlycemicThresholds { TargetBottom = 70, TargetTop = 180 };

        RangeAnalyticsReader.PersonalTargetSteps(Schedule(("00:00", 70, 180)), consensus).Should().BeEmpty();
        RangeAnalyticsReader.PersonalTargetSteps(Schedule(), consensus).Should().BeEmpty();
        RangeAnalyticsReader.PersonalTargetSteps(null, consensus).Should().BeEmpty();
        RangeAnalyticsReader.PersonalTargetSteps(Schedule(("00:00", 70, 180), ("22:00", 70, 170)), consensus)
            .Should().HaveCount(2);
    }

    [Fact]
    public async Task ReadDeliveryRecordsAsync_CountsEveryRecordItRead()
    {
        _boluses
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), End, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? _, string? _, string? _, int _, int _, bool _, BolusKind? kind, DateTime? _, Guid? _, CancellationToken _) =>
                kind == BolusKind.Manual
                    ? [new Bolus { Timestamp = Start.AddHours(8), Insulin = 4 }, new Bolus { Timestamp = Start.AddHours(12), Insulin = 3 }]
                    : [new Bolus { Timestamp = Start.AddHours(9), Insulin = 0.2, Automatic = true }]);
        _carbs
            .Setup(r => r.GetAsync(
                Start, End, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake { Timestamp = Start.AddHours(8), Carbs = 45 }]);
        SetupTempBasalWithoutAScheduledRate();

        var read = await _insulinDelivery.ReadDeliveryRecordsAsync(Start, End, CancellationToken.None);

        read.Count.Should().Be(5, "two manual boluses, one algorithm bolus, one temp basal and one carb intake");
    }

    [Fact]
    public async Task CalculateOverTheDeliveryRecords_WithNoScheduleInForce_TotalsTheSameAsReadAsyncButForTheSplit()
    {
        SetupTempBasalWithoutAScheduledRate();

        var filled = (await _insulinDelivery.ReadAsync(Start, End, CancellationToken.None)).Statistics;
        _schedule.Verify(
            r => r.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);
        _schedule.Invocations.Clear();
        _stateSpans.Invocations.Clear();

        var unfilled = await FiguresWithoutTheScheduleAsync();

        _schedule.Verify(
            r => r.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        _stateSpans.Verify(r => r.GetByCategories(
            It.Is<IEnumerable<StateSpanCategory>>(c => c.Contains(StateSpanCategory.Override)),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
        unfilled.Should().BeEquivalentTo(filled, options => options
            .Excluding(s => s.ScheduledBasal)
            .Excluding(s => s.AdditionalBasal)
            .Excluding(s => s.ScheduledBasalPerDay)
            .Excluding(s => s.BasalScheduleMissingHours));
        filled.BasalScheduleMissingHours.Should().BePositive();
        unfilled.BasalScheduleMissingHours.Should().Be(0, "a schedule that was not read is not known to be missing");
        unfilled.TotalBasal.Should().Be(2);
        unfilled.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task CalculateOverTheDeliveryRecords_WithAScheduleInForce_ReadsNoScheduleAndTotalsLessThanReadAsync()
    {
        SetupTempBasalWithoutAScheduledRate();
        SetupFlatSchedule(0.5);

        var filled = (await _insulinDelivery.ReadAsync(Start, End, CancellationToken.None)).Statistics;
        _schedule.Invocations.Clear();
        _stateSpans.Invocations.Clear();

        var unfilled = await FiguresWithoutTheScheduleAsync();

        _schedule.Invocations.Should().BeEmpty();
        _stateSpans.Verify(r => r.GetByCategories(
            It.Is<IEnumerable<StateSpanCategory>>(c => c.Contains(StateSpanCategory.Override)),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
        unfilled.TotalBasal.Should().Be(2);
        filled.TotalBasal.Should().Be(80.5);
        unfilled.IsBasalEstimated.Should().BeTrue();
        filled.IsBasalEstimated.Should().BeTrue("the loop's first record is ten hours into the window");
    }

    private async Task<InsulinDeliveryStatistics> FiguresWithoutTheScheduleAsync()
    {
        var records = await _insulinDelivery.ReadDeliveryRecordsAsync(Start, End, CancellationToken.None);
        var basal = await _insulinDelivery.DeliverAsync(
            records.Insulin.Basal, Start, End, BasalScheduleAccess.NotReadable, CancellationToken.None);
        return _insulinDelivery.Calculate(records, basal, Start, End);
    }

    [Fact]
    public async Task ReadAsync_ForAPumpThatRecordsNoTemps_CountsTheScheduleOverTheWindowOnly()
    {
        SetupFlatSchedule(0.5);
        _carbs
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake { Timestamp = Start.AddHours(12), Carbs = 20 }]);

        var statistics = (await _insulinDelivery.ReadAsync(Start, End, CancellationToken.None)).Statistics;

        statistics.TotalBasal.Should().Be(84, "7 days at 0.5 U/h; the schedule read from the temp basal read start adds no time before the window");
        statistics.BasalCount.Should().Be(0, "the fill is not a delivery record");
        statistics.IsBasalEstimated.Should().BeFalse();
        var readFrom = new DateTimeOffset(StatisticsService.TempBasalReadStart(Start), TimeSpan.Zero).ToUnixTimeMilliseconds();
        _schedule.Verify(
            s => s.GetSegmentsAsync(readFrom, new DateTimeOffset(End, TimeSpan.Zero).ToUnixTimeMilliseconds(), It.IsAny<CancellationToken>()),
            Times.Once);
        _schedule.Invocations.Should().ContainSingle("the temp basal rates and the fill share one read of the schedule");
    }

    [Fact]
    public async Task ReadAsync_WithBasalInjectionsAndNoTempWithoutARate_ReadsNoSchedule()
    {
        SetupFlatSchedule(0.5);
        _injections
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BasalInjection { Timestamp = Start.AddHours(1), Units = 22 }]);

        var statistics = (await _insulinDelivery.ReadAsync(Start, End, CancellationToken.None)).Statistics;

        statistics.TotalBasal.Should().Be(22);
        statistics.IsBasalEstimated.Should().BeTrue("one dose does not tell the basal of a week");
        _schedule.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadAsync_WithNoBasalSchedule_LeavesTheSplitUnknown_AndCountsTheTotal()
    {
        SetupTempBasalWithoutAScheduledRate();

        var statistics = (await _insulinDelivery.ReadAsync(Start, End, CancellationToken.None)).Statistics;

        statistics.TotalBasal.Should().Be(2);
        statistics.ScheduledBasal.Should().BeNull();
        statistics.AdditionalBasal.Should().BeNull();
    }

    [Fact]
    public async Task ReadAsync_WithABasalSchedule_CountsItUnderATempAndBetweenTemps()
    {
        SetupTempBasalWithoutAScheduledRate();
        SetupFlatSchedule(0.5);

        var statistics = (await _insulinDelivery.ReadAsync(Start, End, CancellationToken.None)).Statistics;

        statistics.ScheduledBasal.Should().Be(79, "the temp's hour and the 157 hours after it, at 0.5 U/h");
        statistics.AdditionalBasal.Should().Be(1.5);
        statistics.TotalBasal.Should().Be(80.5);
        statistics.IsBasalEstimated.Should().BeTrue("the loop's first record is ten hours into the window");
    }

    private void SetupFlatSchedule(double rate) =>
        _schedule
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) =>
                new[] { new BasalSegment(from, to, rate, rate, "Default") }.ToAsyncEnumerable());

    private void SetupTempBasalWithoutAScheduledRate()
    {
        _stateSpans
            .Setup(r => r.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>>());
        _tempBasals
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            [
                new TempBasal
                {
                    StartTimestamp = Start.AddHours(10),
                    EndTimestamp = Start.AddHours(11),
                    Rate = 2,
                    Origin = TempBasalOrigin.Algorithm,
                },
            ]);
    }

    private static List<SensorGlucose> Readings() =>
        [.. Enumerable.Range(0, 2 * 288).Select(i => new SensorGlucose { Timestamp = Start.AddMinutes(5 * i), Mgdl = 120 })];

    private static TargetRangeSchedule Schedule(params (string Time, double Low, double High)[] entries) => new()
    {
        ProfileName = "Default",
        Entries = [.. entries.Select(e => new TargetRangeEntry { Time = e.Time, Low = e.Low, High = e.High })],
    };

    private void VerifyCarbReads(Times times) =>
        _carbs.Verify(r => r.GetAsync(
            Start, End, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), times);

    private void VerifyBolusReads(BolusKind kind, Times times) =>
        _boluses.Verify(r => r.GetAsync(
            kind == BolusKind.Manual ? Start : Start.AddHours(-72), End, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            kind, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), times);
}
