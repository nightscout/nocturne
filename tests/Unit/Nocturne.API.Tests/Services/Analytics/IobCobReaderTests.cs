using Nocturne.Infrastructure.Data.Services;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.Core.Clinical.LoopAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Services.ChartData.Stages;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

public class IobCobReaderTests
{
    private readonly List<ApsSnapshot> _snapshots = [];
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly List<Bolus> _storedBoluses = [];
    private readonly List<TempBasal> _storedTempBasals = [];
    private readonly List<CarbIntake> _storedCarbs = [];
    private readonly List<PumpSnapshot> _storedStatuses = [];
    private readonly Mock<ITherapyTimelineResolver> _timelines = new();
    private readonly Mock<IStateSpanRepository> _stateSpans = MockStateSpans.Empty();
    private readonly Mock<IApsSnapshotRepository> _seriesAps = new();
    private readonly Mock<IPumpSnapshotRepository> _seriesPump = new();

    private double? _dia = 4.0;
    private double? _carbsPerHour = 30.0;
    private double? _carbRatio = 10.0;

    private TherapySnapshot FlatTherapy() => new(
        dia: _dia, carbsPerHour: _carbsPerHour, timezone: null, ccpPercentage: null, ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 50.0 }],
        carbRatioEntries: _carbRatio is { } ratio ? [new ScheduleEntry { TimeAsSeconds = 0, Value = ratio }] : []);

    /// <summary>Who reads: for a clamped one the stores hide each record that started before <see cref="_edge"/>, as the policies do.</summary>
    private CategoryReadContext _reads = new();
    private TimeProvider _time = TimeProvider.System;
    private DateTime _edge;

    private bool Shown(DateTime start) => !_reads.IsHistoryClamped || start >= _edge;

    public IobCobReaderTests()
    {
        _boluses
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool descending, BolusKind? _, DateTime? _, Guid? _, CancellationToken _) =>
                (descending ? _storedBoluses.OrderByDescending(b => b.Timestamp) : _storedBoluses.OrderBy(b => b.Timestamp))
                    .Where(b => Shown(b.Timestamp) && b.Timestamp >= from && b.Timestamp <= to)
                    .Take(limit)
                    .ToList()
                    .AsEnumerable());
        _boluses
            .Setup(r => r.GetExtendedRunningAtAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime at, CancellationToken _) => _storedBoluses.Where(b => Shown(b.Timestamp))
                .Where(b => b.Timestamp < at && b.Timestamp.AddMinutes(b.Duration ?? 0) > at)
                .ToList());
        _tempBasals
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool descending, CancellationToken _) =>
                (descending
                    ? _storedTempBasals.OrderByDescending(t => t.StartTimestamp)
                    : _storedTempBasals.OrderBy(t => t.StartTimestamp))
                .Where(t => Shown(t.StartTimestamp) && t.StartTimestamp >= from && t.StartTimestamp <= to)
                .Take(limit)
                .ToList()
                .AsEnumerable());
        _carbs
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, DateTime? _, Guid? _, CancellationToken _) =>
                _storedCarbs.Where(c => Shown(c.Timestamp) && c.Timestamp >= from && c.Timestamp <= to).ToList());
        _timelines
            .Setup(r => r.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, string? _, CancellationToken _) =>
                new TherapyTimeline([new TherapySegment(from, to, FlatTherapy())]));
        _seriesAps
            .Setup(r => r.GetIobCobPointsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _seriesPump
            .Setup(r => r.GetIobPointsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _seriesPump
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                _storedStatuses.Where(s => s.Timestamp >= from && s.Timestamp <= to).ToList().AsEnumerable());
    }

    private IobCobReader NewReader(
        string? partition = "full", ICobCalculator? cobCalculator = null,
        IMemoryCache? local = null, ScheduleReading reading = ScheduleReading.Aaps) =>
        NewReader(out _, partition, cobCalculator, local, reading);

    private IobCobReader NewReader(
        out IobCalculator iob, string? partition = "full", ICobCalculator? cobCalculator = null,
        IMemoryCache? local = null, ScheduleReading reading = ScheduleReading.Aaps)
    {
        var aps = new Mock<IApsSnapshotRepository>();
        aps.Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                _snapshots
                    .Where(s => s.Timestamp >= from && s.Timestamp <= to)
                    .OrderByDescending(s => s.Timestamp)
                    .Take(limit)
                    .ToList()
                    .AsEnumerable());
        var pump = new Mock<IPumpSnapshotRepository>();
        pump.Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<PumpSnapshot>());

        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _dia);
        therapy.Setup(t => t.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _carbsPerHour);
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(50.0);
        var carbRatio = new Mock<ICarbRatioResolver>();
        carbRatio.Setup(c => c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _carbRatio);

        iob = new IobCalculator(
            therapy.Object, sensitivity.Object, MockBasalSegments.Flat(1.0).Object, aps.Object, pump.Object, _stateSpans.Object);
        var cob = new CobCalculator(
            iob, sensitivity.Object, carbRatio.Object, therapy.Object, aps.Object);

        return new IobCobReader(
            iob, cobCalculator ?? cob, _boluses.Object, _tempBasals.Object, _carbs.Object,
            _timelines.Object, MockBasalSegments.Flat(1.0).Object, ExtendedBolusSchedules.Of(MockBasalSegments.Flat(1.0).Object), _stateSpans.Object, _seriesAps.Object, _seriesPump.Object,
            TestTenantCache.Create(local, partition: partition), new ScheduleConvention { Reading = reading },
            _reads, _time, NullLogger<IobCobReader>.Instance);
    }

    private void Snapshot(AidAlgorithm algorithm, int minutesAgo, double? iob, double? cob) =>
        _snapshots.Add(new ApsSnapshot
        {
            AidAlgorithm = algorithm,
            Timestamp = DateTime.UtcNow.AddMinutes(-minutesAgo),
            Iob = iob,
            Cob = cob,
        });

    private static long NowMills => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static Task<IobCobReading> Live(IobCobReader reader) => reader.ReadTotalAsync(NowMills, live: true);

    private void VerifyBolusReads(Times times) =>
        _boluses.Verify(
            r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
            times);

    [Theory]
    [InlineData(AidAlgorithm.AndroidAps)]
    [InlineData(AidAlgorithm.Trio)]
    [InlineData(AidAlgorithm.OpenAps)]
    public async Task RecentOrefSnapshot_SuppliesIobAndCob_WithNoTreatments(AidAlgorithm algorithm)
    {
        Snapshot(algorithm, 5, iob: 1.254, cob: 23);

        var current = await Live(NewReader());

        current.Iob.Iob.Should().Be(1.254);
        current.Iob.Display.Should().Be("1.25");
        current.Iob.Source.Should().Be("OpenAPS");
        current.Cob!.Cob.Should().Be(23);
        current.Cob.Source.Should().Be("OpenAPS");
        current.HasIob.Should().BeTrue();
        current.HasCob.Should().BeTrue();
    }

    /// <summary>Started 25 hours ago, before the 24 hours of boluses read, and given until 13 hours ago.</summary>
    [Fact]
    public async Task AnExtendedBolusStillRunningWhenTheReadStarts_CountsInTheTotalAndInTheSeries()
    {
        _dia = 16;
        var now = NowMills;
        _storedBoluses.Add(new Bolus
        {
            Timestamp = now.ToUtcDateTime().AddHours(-25),
            Insulin = 28,
            BolusType = Nocturne.Core.Models.V4.BolusType.Square,
            Duration = 12 * 60,
        });
        _storedBoluses.Add(new Bolus { Timestamp = now.ToUtcDateTime().AddHours(-25), Insulin = 5 });
        var reader = NewReader();

        var total = await reader.ReadTotalAsync(now, live: false);
        var series = await reader.ReadSeriesAsync(new IobCobSeriesWindow(now, now, 60_000), now, readCarbs: false);

        total.Inputs.Boluses.Should().ContainSingle();
        total.HasIob.Should().BeTrue();
        total.Iob.Iob.Should().BeGreaterThan(0.1);
        series.Ticks.Single().Iob.Should().Be(total.Iob.Iob);
    }

    [Fact]
    public async Task DeviceTotals_AreThoseTheLiveTotalPrefers()
    {
        Snapshot(AidAlgorithm.Trio, 5, iob: 1.254, cob: 23);
        _storedBoluses.Add(new Bolus { Timestamp = DateTime.UtcNow.AddMinutes(-30), Insulin = 2 });
        var reader = NewReader();

        var device = await reader.ReadDeviceTotalsAsync(NowMills);
        var live = await Live(reader);

        device.Iob.Should().BeEquivalentTo(live.Iob, options => options.Excluding(iob => iob.TreatmentIob));
        device.Iob.TreatmentIob.Should().BeNull("the boluses are not read");
        device.Cob.Should().BeEquivalentTo(live.Cob);
        device.HasIob.Should().BeTrue();
        device.HasCob.Should().BeTrue();
    }

    [Fact]
    public async Task DeviceTotals_WithNoDevice_AreUnknown_AndNothingIsCalculated()
    {
        _storedBoluses.Add(new Bolus { Timestamp = DateTime.UtcNow.AddMinutes(-30), Insulin = 2 });
        _storedCarbs.Add(new CarbIntake { Timestamp = DateTime.UtcNow.AddMinutes(-30), Carbs = 40 });
        _storedTempBasals.Add(new TempBasal { StartTimestamp = DateTime.UtcNow.AddHours(-1), Rate = 2 });

        var device = await NewReader().ReadDeviceTotalsAsync(NowMills);

        device.HasIob.Should().BeFalse();
        device.IobMissingSettings.Should().BeNull();
        device.HasCob.Should().BeFalse();
        device.CobMissingSettings.Should().BeNull();
        VerifyBolusReads(Times.Never());
    }

    [Fact]
    public async Task DeviceTotals_HoldTheTempBasalsTheTotalsRead()
    {
        foreach (var hoursAgo in new[] { 1, 7, 20, 31, 40 })
            _storedTempBasals.Add(new TempBasal { StartTimestamp = DateTime.UtcNow.AddHours(-hoursAgo), Rate = 1 });
        var reader = NewReader();
        var now = NowMills;

        var device = await reader.ReadDeviceTotalsAsync(now);

        device.Inputs.TempBasals.Should().Equal((await reader.ReadInputsAsync(now)).TempBasals);
        device.Inputs.TempBasals.Should().NotBeEmpty();
    }

    [Fact]
    public async Task SnapshotReportingZero_HasIobAndCob()
    {
        Snapshot(AidAlgorithm.Loop, 3, iob: 0, cob: 0);

        var current = await Live(NewReader());

        current.HasIob.Should().BeTrue();
        current.HasCob.Should().BeTrue();
    }

    [Fact]
    public async Task TreatmentsAlone_HaveIobAndCobOnlyForWhatTheyHold()
    {
        _storedBoluses.Add(new Bolus { Timestamp = DateTime.UtcNow.AddMinutes(-30), Insulin = 2 });

        var current = await Live(NewReader());

        current.HasIob.Should().BeTrue();
        current.HasCob.Should().BeFalse();
    }

    [Fact]
    public async Task TempBasalThatEndedBeforeTheInsulinWindow_HasNoIob()
    {
        _storedTempBasals.Add(new TempBasal
        {
            StartTimestamp = DateTime.UtcNow.AddHours(-30),
            EndTimestamp = DateTime.UtcNow.AddHours(-20),
            Rate = 1,
        });

        var current = await Live(NewReader());

        current.Inputs.TempBasals.Should().HaveCount(1);
        current.HasIob.Should().BeFalse();
    }

    [Fact]
    public async Task TempBasalStillRunningInTheInsulinWindow_HasIob()
    {
        _storedTempBasals.Add(new TempBasal
        {
            StartTimestamp = DateTime.UtcNow.AddHours(-12),
            EndTimestamp = null,
            Rate = 1,
        });

        var current = await Live(NewReader());

        current.HasIob.Should().BeTrue();
    }

    [Fact]
    public async Task RecentLoopSnapshot_SuppliesItsValuesAndNamesLoop()
    {
        Snapshot(AidAlgorithm.Loop, 3, iob: 0.8, cob: 12);

        var current = await Live(NewReader());

        current.Iob.Iob.Should().Be(0.8);
        current.Iob.Source.Should().Be("Loop");
        current.Cob!.Cob.Should().Be(12);
        current.Cob.Source.Should().Be("Loop");
    }

    [Fact]
    public async Task SnapshotOlderThanThirtyMinutes_FallsBackToTreatments()
    {
        Snapshot(AidAlgorithm.AndroidAps, 45, iob: 9.99, cob: 99);
        _storedBoluses.Add(new Bolus { Timestamp = DateTime.UtcNow.AddMinutes(-30), Insulin = 2 });

        var current = await Live(NewReader());

        current.Iob.Source.Should().NotBe("OpenAPS");
        current.Iob.Iob.Should().BeInRange(0.01, 2);
        current.Cob!.Cob.Should().Be(0);
    }

    [Fact]
    public async Task SnapshotOlderThanTenMinutes_KeepsItsIobAndLosesItsCob()
    {
        Snapshot(AidAlgorithm.Trio, 11, iob: 1.5, cob: 99);

        var current = await Live(NewReader());

        current.Iob.ReportedByDevice.Should().BeTrue();
        current.Iob.Iob.Should().Be(1.5);
        current.Cob!.ReportedByDevice.Should().BeFalse();
        current.Cob.Cob.Should().Be(0);
    }

    [Fact]
    public async Task NoSnapshotAndNoTreatments_IsZero()
    {
        var current = await Live(NewReader());

        current.Iob.Iob.Should().Be(0);
        current.Iob.Display.Should().Be("0");
        current.Cob!.Cob.Should().Be(0);
        current.HasIob.Should().BeFalse();
        current.HasCob.Should().BeFalse();
    }

    [Fact]
    public async Task ReadsTheLookbacks_EndingAtTheInstant()
    {
        var at = NowMills - 3 * 60 * 60 * 1000;
        var atUtc = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime;

        await NewReader().ReadInputsAsync(at);

        var insulinFrom = atUtc.AddHours(-24);
        var tempFrom = atUtc.AddHours(-48);
        _boluses.Verify(r => r.GetAsync(
            insulinFrom, atUtc, null, null, It.IsAny<int>(), 0, false,
            It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
        _tempBasals.Verify(r => r.GetAsync(
            tempFrom, atUtc, null, null, It.IsAny<int>(), 0, false, It.IsAny<CancellationToken>()), Times.Once);
        _carbs.Verify(r => r.GetAsync(
            atUtc.AddHours(-24), atUtc, null, null, It.IsAny<int>(), 0, false,
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ASuspendRunningForTenHours_GivesTheIobTheChartsNewestTickGives()
    {
        var at = NowMills;
        var suspendStart = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime.AddHours(-10);
        var suspend = new TempBasal { StartTimestamp = suspendStart, Rate = 0, ScheduledRate = 1.0 };
        _storedTempBasals.Add(suspend);

        var read = await NewReader(out var iobCalculator).ReadTotalAsync(at, live: false);

        var snapshot = new TherapySnapshot(
            dia: 4.0, carbsPerHour: 30.0, timezone: null, ccpPercentage: null, ccpTimeshiftMs: 0,
            sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 50.0 }],
            carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 10.0 }]);
        var timeline = new TherapyTimeline([new TherapySegment(at - 24L * 60 * 60 * 1000, at + 1, snapshot)]);
        var chartTick = IobCobSeries.Build(
            iobCalculator, Mock.Of<ICobCalculator>(), [], [], [suspend], PumpSuspensions.None, timeline,
            new ScheduledBasal(MockBasalSegments.Over(at - 24L * 60 * 60 * 1000, at + 1, [new ScheduleEntry { TimeAsSeconds = 0, Value = 1.0 }]), []),
            null, at, at, at, 5 * 60 * 1000).Single();

        chartTick.Iob.Should().BeLessThan(0);
        read.Iob.Iob.Should().BeApproximately(chartTick.Iob, 0.001);
    }

    [Fact]
    public async Task MoreThanAThousandTempsInTheWindow_StillReadsTheNewest()
    {
        var at = NowMills;
        var atUtc = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime;
        for (var i = 0; i < 1200; i++)
        {
            _storedTempBasals.Add(new TempBasal
            {
                StartTimestamp = atUtc.AddMinutes(-30 - i),
                EndTimestamp = atUtc.AddMinutes(-29 - i),
                Rate = 0,
                ScheduledRate = 1.0,
            });
        }
        var newest = new TempBasal { StartTimestamp = atUtc.AddMinutes(-10), Rate = 0, ScheduledRate = 1.0 };
        _storedTempBasals.Add(newest);

        var inputs = await NewReader().ReadInputsAsync(at);

        inputs.TempBasals.Should().HaveCount(1201);
        inputs.TempBasals.Should().Contain(newest);
    }

    [Fact]
    public async Task SecondLiveReadWithinAMinute_IsServedFromTheCache()
    {
        var reader = NewReader();

        await Live(reader);
        await Live(reader);

        VerifyBolusReads(Times.Once());
    }

    [Fact]
    public async Task ALiveReadAsNightscoutReadsIt_IsNeverServedToAReadAsAapsReadsIt()
    {
        using var local = new MemoryCache(new MemoryCacheOptions());

        await Live(NewReader(local: local, reading: ScheduleReading.Nightscout));
        await Live(NewReader(local: local, reading: ScheduleReading.Aaps));
        await Live(NewReader(local: local, reading: ScheduleReading.Nightscout));

        VerifyBolusReads(Times.Exactly(2));
    }

    [Fact]
    public async Task ReaderWithoutAPartition_NeverTouchesTheCache()
    {
        var reader = NewReader(partition: null);

        await Live(reader);
        await Live(reader);

        VerifyBolusReads(Times.Exactly(2));
    }

    [Fact]
    public async Task AFreshRead_SeesASnapshotTheCacheDoesNot_AndTheNextCachedReadIsNoOlder()
    {
        var reader = NewReader();
        Snapshot(AidAlgorithm.Trio, 5, iob: 1.5, cob: 10);
        await Live(reader);
        Snapshot(AidAlgorithm.Trio, 0, iob: 2.5, cob: 20);

        var fresh = await reader.ReadFreshTotalAsync(NowMills);
        var cached = await Live(reader);

        fresh.Iob.Iob.Should().Be(2.5);
        fresh.Cob!.Cob.Should().Be(20);
        cached.Should().BeSameAs(fresh);
        VerifyBolusReads(Times.Exactly(2));
    }

    [Fact]
    public async Task AFreshReadOfAnEarlierInstant_DoesNotReplaceTheLaterOne()
    {
        var reader = NewReader();
        var now = NowMills;

        var later = await reader.ReadFreshTotalAsync(now);
        await reader.ReadFreshTotalAsync(now - Minute);

        (await Live(reader)).Should().BeSameAs(later);
    }

    [Fact]
    public async Task ACachedReadOvertakenByAFreshOneOfALaterInstant_GivesAndKeepsTheLaterOne()
    {
        var slow = new TaskCompletionSource<IEnumerable<Bolus>>();
        _boluses
            .SetupSequence(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(slow.Task)
            .ReturnsAsync([]);
        var reader = NewReader();
        var now = NowMills;

        var overtaken = reader.ReadTotalAsync(now - Minute, live: true);
        var later = await reader.ReadFreshTotalAsync(now);
        slow.SetResult([]);

        (await overtaken).Should().BeSameAs(later);
        (await Live(reader)).Should().BeSameAs(later);
    }

    [Fact]
    public async Task AFreshReadWithoutAPartition_LeavesNothingInTheCache()
    {
        var reader = NewReader(partition: null);

        var fresh = await reader.ReadFreshTotalAsync(NowMills);

        (await Live(reader)).Should().NotBeSameAs(fresh);
    }

    [Theory]
    [InlineData(AidAlgorithm.Loop)]
    [InlineData(AidAlgorithm.Trio)]
    public async Task ADeviceTotal_NamesItsAlgorithmAndHowLongItHolds(AidAlgorithm algorithm)
    {
        Snapshot(algorithm, 5, iob: 1.5, cob: 10);

        var current = await Live(NewReader());

        var status = _snapshots[0].Mills;
        current.Iob.DeviceAlgorithm.Should().Be(algorithm);
        current.Iob.DeviceHoldsUntil.Should().Be(status + 30 * Minute);
        current.Cob!.DeviceAlgorithm.Should().Be(algorithm);
        current.Cob.DeviceHoldsUntil.Should().Be(status + 10 * Minute);
    }

    [Fact]
    public async Task AReadAtAPastInstant_IsNeverServedFromTheLiveCache()
    {
        var reader = NewReader();
        Snapshot(AidAlgorithm.AndroidAps, 5, iob: 1.5, cob: 10);
        await Live(reader);

        var past = await reader.ReadTotalAsync(NowMills - 3 * 60 * 60 * 1000, live: false);

        past.Iob.Iob.Should().Be(0);
        VerifyBolusReads(Times.Exactly(2));
    }

    [Fact]
    public async Task ACobFailure_LeavesTheIob()
    {
        Snapshot(AidAlgorithm.AndroidAps, 5, iob: 1.5, cob: 10);
        var failing = new Mock<ICobCalculator>();
        failing
            .Setup(c => c.CalculateTotalAsync(It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cob"));

        var current = await Live(NewReader(cobCalculator: failing.Object));

        current.Iob.Iob.Should().Be(1.5);
        current.Cob.Should().BeNull();
    }

    [Fact]
    public async Task AnUnknownCob_CarriesTheReasonTheCalculatorGave_AndAKnownOrFailedOneCarriesNone()
    {
        var unknown = new Mock<ICobCalculator>();
        unknown
            .Setup(c => c.CalculateTotalAsync(It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CobResult?)null)
            .Callback((List<CarbIntake> _, List<Bolus>? _, List<TempBasal>? _, PumpSuspensions _, long _, bool _, Action<IReadOnlyList<MissingTherapySetting>>? onUnknown, CancellationToken _) =>
                onUnknown!([MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate]));
        var failing = new Mock<ICobCalculator>();
        failing
            .Setup(c => c.CalculateTotalAsync(It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cob"));

        var withReason = await Live(NewReader(cobCalculator: unknown.Object));
        var failed = await Live(NewReader(cobCalculator: failing.Object));
        var known = await Live(NewReader());

        withReason.Cob.Should().BeNull();
        withReason.CobMissingSettings.Should().Equal([MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate]);
        failed.CobMissingSettings.Should().BeNull();
        known.CobMissingSettings.Should().BeNull();
    }

    private const long Minute = 60 * 1000;
    private const long Hour = 60 * Minute;
    private static readonly long SeriesFirstTick = new DateTimeOffset(2024, 1, 15, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static readonly IobCobSeriesWindow Series = new(SeriesFirstTick, SeriesFirstTick + Hour, 5 * Minute);

    private static DateTime Utc(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;

    [Fact]
    public async Task ASeries_CountsAnOpenTempThatBeganTenHoursBeforeTheFirstTick()
    {
        _storedTempBasals.Add(new TempBasal
        {
            StartTimestamp = Utc(SeriesFirstTick - 10 * Hour),
            Rate = 0,
            Origin = TempBasalOrigin.Suspended,
        });

        var read = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: true);

        read.TempBasals.Should().ContainSingle();
        read.Ticks[0].BasalIob.Should().BeLessThan(0);
    }

    private async Task<(IobCobReading Reading, IobCobTick Tick)> ReadBothAsync(long at)
    {
        var reader = NewReader();
        var series = await reader.ReadSeriesAsync(new IobCobSeriesWindow(at, at, 5 * Minute), at, readCarbs: true);
        return (await reader.ReadTotalAsync(at, live: false), series.Ticks.Single());
    }

    /// <summary>The IOB at the first point of a chart that starts at <paramref name="at"/> and ends <paramref name="length"/> later.</summary>
    private async Task<double?> ChartIobAsync(long at, long length = 5 * Minute) =>
        (await ChartAsync(at, length)).IobSeries[0].Value;

    private async Task<ChartDataContext> ChartAsync(long at, long length, int intervalMinutes = 5)
    {
        NewReader(out var iob);
        var fetch = new DataFetchStage(
            Mock.Of<ISensorGlucoseRepository>(), _boluses.Object, _carbs.Object, Mock.Of<IBGCheckRepository>(),
            Mock.Of<IDeviceEventRepository>(), _tempBasals.Object, _seriesAps.Object, _seriesPump.Object, _stateSpans.Object,
            ExtendedBolusSchedules.Of(MockBasalSegments.None().Object), MockProfileActivations.None().Object,
            Mock.Of<ISystemEventRepository>(), Mock.Of<ITrackerRepository>(),
            Mock.Of<IBasalInjectionRepository>(), NullLogger<DataFetchStage>.Instance, Mock.Of<IHeartRateService>(),
            Mock.Of<IStepCountService>(), Mock.Of<IFluidIntakeService>(), Mock.Of<ISleepService>(),
            _reads.IsHistoryClamped ? _time : new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(at + length)));
        var stage = new IobCobComputeStage(
            iob, Mock.Of<ICobCalculator>(),
            Mock.Of<IBasalSeriesBuilder>(b => b.BuildAsync(
                It.IsAny<List<TempBasal>>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<IReadOnlyList<ScaleFactorInterval>>(), It.IsAny<long?>(),
                It.IsAny<CancellationToken>()) == Task.FromResult(new List<BasalPoint>())),
            _timelines.Object, MockBasalSegments.Flat(1.0).Object, TestTenantCache.Create(), _reads, NullLogger<IobCobComputeStage>.Instance);
        var fetched = await fetch.ExecuteAsync(
            new ChartDataContext { StartTime = at, EndTime = at + length, IntervalMinutes = intervalMinutes }, CancellationToken.None);

        return await stage.ExecuteAsync(fetched, CancellationToken.None);
    }

    [Fact]
    public async Task ABolusEachMinute_CountsInFullAtTheFirstPointOfADayLongChart()
    {
        for (var t = SeriesFirstTick - 24 * Hour; t <= SeriesFirstTick + 24 * Hour; t += Minute)
            _storedBoluses.Add(new Bolus { Timestamp = Utc(t), Insulin = 0.05, Kind = BolusKind.Algorithm });
        var window = new IobCobSeriesWindow(SeriesFirstTick, SeriesFirstTick + 24 * Hour, 5 * Minute);

        var series = await NewReader().ReadSeriesAsync(window, window.LastTick, readCarbs: false);

        series.Ticks[0].Iob.Should().BeGreaterThan(1);
        (await ChartIobAsync(SeriesFirstTick, 24 * Hour)).Should().Be(series.Ticks[0].Iob);
    }

    /// <summary>
    /// 10 units, 9 hours into 10. On the iob.js curve that is minute 162 of 180, x = 17.4: 0.001323 x^2 - 0.054233 x + 0.55556
    /// leaves 0.0125 of the dose. The bolus's own DIA counts over a shorter one in the profile.
    /// </summary>
    [Theory]
    [InlineData(10.0, null)]
    [InlineData(4.0, 10.0)]
    [InlineData(null, 10.0)]
    public async Task ABolusNineHoursAgoUnderATenHourDia_CountsInTheReadingTheSeriesAndTheChart(double? profileDia, double? ownDia)
    {
        _dia = profileDia;
        _storedBoluses.Add(new Bolus
        {
            Timestamp = Utc(SeriesFirstTick - 9 * Hour),
            Insulin = 10,
            InsulinContext = ownDia is { } dia ? new TreatmentInsulinContext { Dia = dia } : null,
        });

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        reading.Iob.Iob.Should().BeApproximately(0.125, 0.001);
        reading.HasIob.Should().BeTrue();
        (await ChartIobAsync(SeriesFirstTick)).Should().Be(reading.Iob.Iob);
        tick.Iob.Should().Be(reading.Iob.Iob);
    }

    [Fact]
    public async Task ASuspendNineHoursAgoUnderATenHourDia_CountsInTheReadingAndInTheSeries()
    {
        _dia = 10;
        _storedTempBasals.Add(new TempBasal
        {
            StartTimestamp = Utc(SeriesFirstTick - 10 * Hour),
            EndTimestamp = Utc(SeriesFirstTick - 9 * Hour),
            Rate = 0,
            ScheduledRate = 10,
            Origin = TempBasalOrigin.Suspended,
        });

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        reading.Iob.BasalIob.Should().BeLessThan(-0.01);
        reading.HasIob.Should().BeTrue();
        tick.Iob.Should().Be(reading.Iob.Iob);
    }

    [Theory]
    [InlineData(7, null)]
    [InlineData(9, 0.0)]
    [InlineData(20, 0.0)]
    public async Task WithNoDia_ABolusLeavesTheReadingUnknownForAsLongAsTheSeries(int hoursAgo, double? expected)
    {
        _dia = null;
        _storedBoluses.Add(new Bolus { Timestamp = Utc(SeriesFirstTick - hoursAgo * Hour), Insulin = 10 });
        _storedCarbs.Add(new CarbIntake { Timestamp = Utc(SeriesFirstTick - 5 * Hour), Carbs = 200 });

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        reading.Iob.Iob.Should().Be(expected);
        tick.Iob.Should().Be(expected);
        reading.HasIob.Should().BeFalse();
        (reading.Cob is null).Should().Be(expected is null);
        tick.Cob.Should().Be(reading.Cob?.Cob);
    }

    [Theory]
    [InlineData(7, null)]
    [InlineData(9, 0.0)]
    [InlineData(20, 0.0)]
    public async Task WithNoDia_ATempBasalLeavesTheReadingUnknownForAsLongAsTheSeries(int endedHoursAgo, double? expected)
    {
        _dia = null;
        _storedTempBasals.Add(new TempBasal
        {
            StartTimestamp = Utc(SeriesFirstTick - (endedHoursAgo + 1) * Hour),
            EndTimestamp = Utc(SeriesFirstTick - endedHoursAgo * Hour),
            Rate = 3,
        });
        _storedCarbs.Add(new CarbIntake { Timestamp = Utc(SeriesFirstTick - 5 * Hour), Carbs = 200 });

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        reading.Iob.Iob.Should().Be(expected);
        tick.Iob.Should().Be(expected);
        (reading.Cob is null).Should().Be(expected is null);
        tick.Cob.Should().Be(reading.Cob?.Cob);
    }

    private void Eat(double grams, long minutesAgo, double units = 0)
    {
        var at = Utc(SeriesFirstTick - minutesAgo * Minute);
        _storedCarbs.Add(new CarbIntake { Timestamp = at, Carbs = grams });
        if (units > 0)
            _storedBoluses.Add(new Bolus { Timestamp = at, Insulin = units });
    }

    /// <summary>The values Nightscout 15.0.9 gives for the same meals at 20 g an hour, a carb ratio of 10 and a DIA of 4 hours.</summary>
    [Theory]
    [InlineData(355, 28.3)]
    [InlineData(365, 25.0)]
    public async Task ALargeMeal_CountsUntilItIsAbsorbed(long minutesAgo, double expected)
    {
        _carbsPerHour = 20;
        Eat(140, minutesAgo);

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        reading.Cob!.Cob.Should().BeApproximately(expected, 0.05);
        reading.Cob.LastCarbs.Should().BeSameAs(_storedCarbs[0]);
        reading.HasCob.Should().BeTrue();
        tick.Cob.Should().BeApproximately(reading.Cob.Cob, 1e-9);
    }

    /// <inheritdoc cref="ALargeMeal_CountsUntilItIsAbsorbed" path="/summary"/>
    [Fact]
    public async Task AMealThatWaitsForAnOlderOne_CountsWhileItIsAbsorbedAfterIt()
    {
        _carbsPerHour = 20;
        Eat(90, 365, units: 8);
        Eat(50, 170, units: 5);

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        reading.Cob!.Cob.Should().BeApproximately(28.3, 0.05);
        tick.Cob.Should().BeApproximately(reading.Cob.Cob, 1e-9);
    }

    /// <summary>The insulin of the first meal no longer acts at the reading, but it acted while that meal was absorbed.</summary>
    [Theory]
    [InlineData("bolus")]
    [InlineData("extended")]
    [InlineData("temp")]
    public async Task InsulinThatDelayedAnOlderMeal_CountsInTheSeriesAsInTheReading(string given)
    {
        _carbsPerHour = 20;
        Eat(100, 10 * 60);
        Eat(100, 6 * 60 + 30);
        var from = Utc(SeriesFirstTick - 6 * Hour);
        if (given == "temp")
            _storedTempBasals.Add(new TempBasal { StartTimestamp = from, EndTimestamp = from.AddHours(1), Rate = 16 });
        else
            _storedBoluses.Add(new Bolus
            {
                Timestamp = from,
                Insulin = 15,
                BolusType = given == "extended" ? Nocturne.Core.Models.V4.BolusType.Square : null,
                Duration = given == "extended" ? 60 : null,
            });

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);
        _storedBoluses.Clear();
        _storedTempBasals.Clear();
        var (withoutInsulin, _) = await ReadBothAsync(SeriesFirstTick);

        reading.Cob!.Cob.Should().BeGreaterThan(withoutInsulin.Cob!.Cob + 1);
        tick.Cob.Should().BeApproximately(reading.Cob.Cob, 1e-9);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(7, false)]
    public async Task AnAbsorbedMeal_StandsBehindAZeroOnlyWhileItIsRecent(int hoursAgo, bool stands)
    {
        Eat(20, hoursAgo * 60);

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        reading.Cob!.Cob.Should().Be(0);
        reading.HasCob.Should().Be(stands);
        tick.Cob.Should().Be(0);
    }

    [Theory]
    [InlineData(20, 5, false)]
    [InlineData(20, 7, true)]
    [InlineData(230, 7, false)]
    public async Task WithNoCarbRatio_AMealLeavesTheCobUnknownWhileItIsRecentOrOnBoard(double grams, int hoursAgo, bool known)
    {
        _carbRatio = null;
        Eat(grams, hoursAgo * 60);

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        (reading.Cob?.Cob).Should().Be(known ? 0 : null);
        tick.Cob.Should().Be(reading.Cob?.Cob);
        tick.CobMissingSettings.Should().BeEquivalentTo(reading.CobMissingSettings);
        reading.CobMissingSettings.Should().BeEquivalentTo(known ? null : new[] { MissingTherapySetting.CarbRatio });
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(7, true)]
    public async Task WithNoAbsorptionRate_AMealLeavesTheCobUnknownWhileItIsRecent(int hoursAgo, bool known)
    {
        _carbsPerHour = null;
        Eat(200, hoursAgo * 60);

        var (reading, tick) = await ReadBothAsync(SeriesFirstTick);

        (reading.Cob is not null).Should().Be(known);
        tick.Cob.Should().Be(reading.Cob?.Cob);
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(9, false)]
    public async Task ABolusPastItsAction_StandsBehindAZeroOnlyWhileItIsRecent(int hoursAgo, bool stands)
    {
        _storedBoluses.Add(new Bolus { Timestamp = Utc(SeriesFirstTick - hoursAgo * Hour), Insulin = 10 });

        var (reading, _) = await ReadBothAsync(SeriesFirstTick);

        reading.Iob.Iob.Should().Be(0);
        reading.HasIob.Should().Be(stands);
    }

    [Fact]
    public async Task ABolusEachMinuteOfTheLookBack_IsRead()
    {
        var newest = Utc(SeriesFirstTick);
        _storedBoluses.AddRange(Enumerable.Range(0, 24 * 60).Select(i => new Bolus { Timestamp = newest.AddMinutes(-i), Insulin = 0.05 }));

        var inputs = await NewReader().ReadInputsAsync(SeriesFirstTick);

        inputs.Boluses.Should().HaveCount(24 * 60);
        inputs.Boluses[^1].Timestamp.Should().Be(newest);
    }

    [Fact]
    public async Task ASeries_CountsABolusInsideTheLookBack()
    {
        _storedBoluses.Add(new Bolus { Timestamp = Utc(SeriesFirstTick - 210 * Minute), Insulin = 2 });

        var read = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: true);

        read.Ticks[0].BolusIob.Should().BeGreaterThan(0);
        read.Ticks.Should().HaveCount(13);
    }

    [Fact]
    public async Task ASeries_ReadsExactlyTheWindowsBounds()
    {
        using var cts = new CancellationTokenSource();

        await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: true, cts.Token);

        var insulinFrom = Utc(SeriesFirstTick - 24 * Hour);
        var to = Utc(Series.LastTick);
        _boluses.Verify(r => r.GetAsync(
            insulinFrom, to, null, null, 12_000, 0, false,
            It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), cts.Token), Times.Once);
        _tempBasals.Verify(r => r.GetAsync(
            Utc(SeriesFirstTick - 48 * Hour), to, null, null, ChartDataService.TempBasalQueryLimit, 0, false, cts.Token), Times.Once);
        _carbs.Verify(r => r.GetAsync(
            Utc(SeriesFirstTick - 24 * Hour), to, null, null, 12_000, 0, false,
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), cts.Token), Times.Once);
        _timelines.Verify(r => r.BuildAsync(
            SeriesFirstTick - 24 * Hour, Series.LastTick + 1 + 8 * Hour, It.IsAny<string?>(), cts.Token), Times.Once);
        _stateSpans.Verify(r => r.GetByCategories(
            It.Is<IEnumerable<StateSpanCategory>>(c => c.SequenceEqual(new[] { StateSpanCategory.Override })),
            insulinFrom, to, cts.Token), Times.Once);
        var deviceFrom = Utc(SeriesFirstTick - 30 * Minute);
        var deviceTo = Utc(Series.LastTick + 5 * Minute);
        _seriesAps.Verify(r => r.GetIobCobPointsAsync(deviceFrom, deviceTo, cts.Token), Times.Once);
        _seriesPump.Verify(r => r.GetIobPointsAsync(deviceFrom, deviceTo, cts.Token), Times.Once);
    }

    [Fact]
    public async Task ASeriesWithoutCarbs_NeverReadsThem()
    {
        _storedCarbs.Add(new CarbIntake { Timestamp = Utc(SeriesFirstTick - Hour), Carbs = 30 });

        var read = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: false);

        read.CarbIntakes.Should().BeEmpty();
        read.Ticks.Should().OnlyContain(t => t.Cob == 0);
        _carbs.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APumpSuspensionNoTempBasalCovers_WithholdsTheScheduledBasal_AsASuspendedTempDoes()
    {
        var now = NowMills;
        var suspendedFrom = now - 2 * Hour;
        var suspendedTo = now - Hour;

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, suspendedTo));
        var fromSpan = await NewReader().ReadTotalAsync(now, live: false);

        MockStateSpans.Hold(_stateSpans);
        _storedTempBasals.Add(new TempBasal
        {
            StartTimestamp = Utc(suspendedFrom),
            EndTimestamp = Utc(suspendedTo),
            Rate = 0,
            Origin = TempBasalOrigin.Suspended,
        });
        var fromTemp = await NewReader().ReadTotalAsync(now, live: false);

        fromTemp.Iob.BasalIob.Should().BeLessThan(-0.1);
        fromSpan.Iob.BasalIob.Should().Be(fromTemp.Iob.BasalIob);
        fromSpan.Iob.Iob.Should().Be(fromTemp.Iob.Iob);
        fromSpan.HasIob.Should().BeTrue("the suspension is insulin withheld inside the window, as the temp is");
        fromTemp.HasIob.Should().BeTrue();
    }

    /// <summary>
    /// Loop says that the pump was suspended for an hour, as <c>pump.suspended</c>. The basal of that hour was not
    /// delivered, so insulin on board is lower than with the same statuses that do not say.
    /// </summary>
    [Fact]
    public async Task ASuspensionLoopReports_WithholdsTheScheduledBasal()
    {
        var now = NowMills;

        MockStateSpans.Hold(_stateSpans, await SpansOfLoopAsync(now, says: true));
        var said = await NewReader().ReadTotalAsync(now, live: false);
        MockStateSpans.Hold(_stateSpans, await SpansOfLoopAsync(now, says: false));
        var unsaid = await NewReader().ReadTotalAsync(now, live: false);
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(now - 2 * Hour, now - Hour));
        var suspended = await NewReader().ReadTotalAsync(now, live: false);

        said.Iob.BasalIob.Should().BeLessThan(-0.1);
        said.Iob.BasalIob.Should().Be(suspended.Iob.BasalIob);
        said.Iob.Iob.Should().Be(suspended.Iob.Iob);
        (unsaid.Iob.BasalIob ?? 0).Should().Be(0);
    }

    /// <summary>
    /// The pump says suspended from 0 to <paramref name="saidUntil"/> hours, then nothing comes until a status that does
    /// not say, or that says delivering, expires that. Basal counted before that status still counts after it.
    /// </summary>
    [Theory]
    [InlineData(0, 72, false)]
    [InlineData(0, 48, null)]
    [InlineData(0, 25, false)]
    [InlineData(2, 26, null)]
    [InlineData(2, 26, false)]
    [InlineData(20, 44, null)]
    [InlineData(20, 44, false)]
    public async Task ASuspensionThatExpires_DoesNotLowerInsulinOnBoard(int saidUntil, int expiredAfter, bool? says)
    {
        var now = NowMills;
        var start = now - expiredAfter * Hour - 5 * 60_000;
        DeviceStatus[] suspended = [.. Enumerable.Range(0, saidUntil + 1).Select(h => LoopStatus(start + h * Hour, true))];

        var open = await SpansOfAsync(suspended);
        MockStateSpans.Hold(_stateSpans, open);
        var before = await NewReader().ReadTotalAsync(now, live: false);
        var expired = await SpansOfAsync([.. suspended, LoopStatus(now, says)]);
        MockStateSpans.Hold(_stateSpans, expired);
        var after = await NewReader().ReadTotalAsync(now, live: false);

        open.Should().ContainSingle().Which.EndTimestamp.Should().BeNull();
        expired.Should().ContainSingle().Which.EndTimestamp.Should().Be(Utc(start + 24 * Hour));
        (after.Iob.Iob ?? 0).Should().BeGreaterThanOrEqualTo(before.Iob.Iob ?? 0);
        (after.Iob.BasalIob ?? 0).Should().BeGreaterThanOrEqualTo(before.Iob.BasalIob ?? 0);
    }

    /// <summary>
    /// A bolus, as from a pen, or a temp basal was recorded three hours ago, during a suspension that the last status
    /// expires. Insulin on board counts the basal from that delivery on, before and after that status.
    /// </summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, false)]
    [InlineData(false, null)]
    [InlineData(false, false)]
    public async Task ADeliveryDuringASuspension_CountsTheSameOnceTheSuspensionExpired(bool bolus, bool? says)
    {
        var now = NowMills;
        var start = now - 25 * Hour;
        var open = await SpansOfAsync(LoopStatus(start, true));
        var expired = await SpansOfAsync(LoopStatus(start, true), LoopStatus(now, says));
        async Task<double> BasalIobAsync(StateSpan[] spans)
        {
            MockStateSpans.Hold(_stateSpans, spans);
            return (await NewReader().ReadTotalAsync(now, live: false)).Iob.BasalIob ?? 0;
        }

        if (bolus)
            _storedBoluses.Add(new Bolus { Timestamp = Utc(now - 3 * Hour), Insulin = 2 });
        else
            _storedTempBasals.Add(new TempBasal { StartTimestamp = Utc(now - 3 * Hour), EndTimestamp = Utc(now - 2 * Hour), Rate = 1 });
        var before = await BasalIobAsync(open);
        var after = await BasalIobAsync(expired);
        _storedBoluses.Clear();
        _storedTempBasals.Clear();
        var withheld = await BasalIobAsync(expired);

        expired.Should().ContainSingle().Which.EndTimestamp.Should().Be(Utc(start + 24 * Hour));
        after.Should().Be(before);
        after.Should().BeGreaterThan(withheld);
    }

    /// <summary>The spans Loop's statuses leave: the pump suspended from two hours to one hour before <paramref name="now"/>.</summary>
    private static Task<StateSpan[]> SpansOfLoopAsync(long now, bool says) => SpansOfAsync(
        LoopStatus(now - 3 * Hour, says ? false : null),
        LoopStatus(now - 2 * Hour, says ? true : null),
        LoopStatus(now - Hour, says ? false : null));

    private static DeviceStatus LoopStatus(long mills, bool? suspended) => new()
    {
        Id = $"loop-{mills}",
        Mills = mills,
        Device = "loop://iPhone",
        Pump = JsonSerializer.Deserialize<PumpStatus>(
            suspended is { } said ? $$"""{ "suspended": {{(said ? "true" : "false")}} }""" : "{}"),
    };

    /// <summary>The pump-mode spans <paramref name="statuses"/>, sent in one upload, leave.</summary>
    private static async Task<StateSpan[]> SpansOfAsync(params DeviceStatus[] statuses)
    {
        using var fold = new PumpStatusFold();
        return await fold.UploadAsync(DateTime.UtcNow, statuses);
    }

    private static readonly DateTime FirstStatus = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>One status arriving, and the basal insulin on board at that time by the spans before it and after it.</summary>
    /// <param name="InsideAnExpired">Whether it is dated in a suspension that had expired when it arrived.</param>
    private sealed record Arrival(string Status, bool InsideAnExpired, double Before, double After);

    /// <summary>
    /// Folds <paramref name="uploads"/>, one status each as <see cref="DeviceStatusDecomposerUnsetSuspendedTests"/>
    /// writes them, and reads insulin on board around each.
    /// </summary>
    private async Task<List<Arrival>> ArriveAsync(string uploads)
    {
        using var fold = new PumpStatusFold();
        _storedStatuses.Clear();
        var arrivals = new List<Arrival>();
        StateSpan[] spans = [];
        foreach (var upload in uploads.Split(" | "))
        {
            var (arrives, status) = (At(upload.Split(' ')[0]), upload.Split(' ')[1]);
            var sent = FirstStatus.AddMinutes(DeviceStatusDecomposerUnsetSuspendedTests.SentAt(status));
            var clock = DeviceStatusDecomposerUnsetSuspendedTests.ClockOf(status);
            var inside = spans.Any(s => s.EndedByExpiry() && s.StartTimestamp <= sent && sent < s.EndTimestamp);
            var before = await BasalIobAsync(spans, arrives);
            bool? says = status[0] switch { 'S' => true, 'D' => false, _ => null };
            _storedStatuses.Add(new PumpSnapshot { Id = Guid.NewGuid(), Timestamp = sent, Suspended = says, Clock = clock is { } read ? FirstStatus.AddMinutes(read).ToString("o") : null });
            spans = await fold.UploadAsync(
                arrives,
                PumpStatusFold.Status(
                    sent, says,
                    clock is { } minute ? FirstStatus.AddMinutes(minute) : null));
            arrivals.Add(new(status, inside, before, await BasalIobAsync(spans, arrives)));
        }

        return arrivals;

        static DateTime At(string time) => FirstStatus.AddMinutes(DeviceStatusDecomposerUnsetSuspendedTests.Minute(time));
    }

    private async Task<double> BasalIobAsync(StateSpan[] spans, DateTime at)
    {
        MockStateSpans.Hold(_stateSpans, spans);
        return (await NewReader().ReadTotalAsync(new DateTimeOffset(at).ToUnixTimeMilliseconds(), live: false)).Iob.BasalIob ?? 0;
    }

    /// <summary>
    /// A status that says suspended, dated before the end at which the suspension expired, says nothing of the time after
    /// it, so the basal that counted before it arrived still counts.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateSuspendedStatus_DatedBeforeTheExpiredEnd_LeavesInsulinOnBoard(bool bolusAtEight)
    {
        if (bolusAtEight)
            _storedBoluses.Add(new Bolus { Timestamp = FirstStatus.AddHours(8), Insulin = 2 });

        var late = (await ArriveAsync("0 S0 | 10 U10 | 25 U25 | 26:30 S5"))[^1];

        late.InsideAnExpired.Should().BeTrue();
        late.After.Should().Be(late.Before);
    }

    /// <summary>
    /// A delivering status after a gap says nothing of the time in it, so the basal that counted before it arrived still
    /// counts. The delivery is at the given minute.
    /// </summary>
    [Theory]
    [InlineData("0 S0 | 20 S20 | 44 D44", null)]
    [InlineData("0 S0 | 6 D6", 120)]
    [InlineData("0 S0 | 0:20 D0:20", 10)]
    [InlineData("0 S0 | 6 D6", null)]
    [InlineData("0 S0 | 1 U1 | 24:05 U24:05 | 24:10 D23:30", 30)]
    [InlineData("0 S0 | 10 U10 | 25 U25 | 25:10 S5 | 26 D26", null)]
    public async Task ADeliveringStatusAfterAGap_DoesNotLowerInsulinOnBoard(string uploads, int? bolusAtMinute)
    {
        if (bolusAtMinute is { } minute)
            _storedBoluses.Add(new Bolus { Timestamp = FirstStatus.AddMinutes(minute), Insulin = 2 });

        var last = (await ArriveAsync(uploads))[^1];

        last.After.Should().BeGreaterThanOrEqualTo(last.Before);
    }

    /// <summary>
    /// A suspended status five minutes before it says when the pump resumed, so the end is its own. No status near the bolus
    /// says suspended, so until then the bolus ended the suspension.
    /// </summary>
    [Fact]
    public async Task ADeliveringStatusJustAfterASuspendedOne_EndsTheSuspensionAtItsOwnTime_AlsoPastADeliveryNoStatusContradicts()
    {
        _storedBoluses.Add(new Bolus { Timestamp = FirstStatus.AddHours(2), Insulin = 2 });

        var last = (await ArriveAsync("0 S0 | 5:55 S5:55 | 6 D6"))[^1];

        last.After.Should().BeLessThan(last.Before);
    }

    /// <summary>
    /// Statuses say suspended every five minutes from hour 0 to 5:55 and delivering at 6, and a bolus or a temp basal is
    /// recorded at 2. The first status after it says that the pump is still suspended, so insulin on board does not fall at 6.
    /// </summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ADeliveryBetweenSuspendedStatuses_IsReadAsNoResume_BeforeAndAfterThePumpResumed(bool bolus, int clockAheadHours)
    {
        var uploads = string.Join(" | ", Enumerable.Range(0, 72).Select(i => (Hour: i / 12, Minute: $"{i % 12 * 5:00}"))
            .Select(t => $"{t.Hour}:{t.Minute} S{t.Hour}:{t.Minute}{(clockAheadHours == 0 ? "" : $"@{t.Hour + clockAheadHours}:{t.Minute}")}"));
        var undisturbed = (await ArriveAsync($"{uploads} | 6 D6"))[^1];
        var at = FirstStatus.AddHours(2);
        if (bolus)
            _storedBoluses.Add(new Bolus { Timestamp = at, Insulin = 2 });
        else
            _storedTempBasals.Add(new TempBasal { StartTimestamp = at, EndTimestamp = at.AddMinutes(30), Rate = 1 });

        var last = (await ArriveAsync($"{uploads} | 6 D6"))[^1];

        last.After.Should().Be(last.Before);
        last.After.Should().BeApproximately(undisturbed.After, 0.01, "a basal record in a suspension counts as withheld");
    }

    /// <summary>The last upload of each history is a status that is sent again, and says nothing new.</summary>
    [Theory]
    [InlineData("0 S0 | 10 U10 | 26 D26 | 26:30 S5 | 26:40 D26", false)]
    [InlineData("0 S0 | 10 U10 | 26 D26 | 26:30 S5 | 26:40 D26", true)]
    [InlineData("0 S0 | 5 S5 | 5:05 U5:05@4:50 | 29:10 D29:10 | 29:15 S5", false)]
    [InlineData("0 S0 | 5 S5 | 5:05 U5:05@4:50 | 29:10 D29:10 | 29:15 S5", true)]
    [InlineData("0 S0 | 5 S5 | 5:05 U5:05@4:50 | 29:10 U29:10 | 29:15 S5", false)]
    [InlineData("0 S0 | 5 S5 | 5:02 S5:02 | 5:05 U5:05@4:50 | 29:10 D29:10 | 29:15 S5", false)]
    public async Task AStatusSentAgainAfterTheSuspensionExpired_LeavesInsulinOnBoard(string uploads, bool bolusAtEight)
    {
        if (bolusAtEight)
            _storedBoluses.Add(new Bolus { Timestamp = FirstStatus.AddHours(8), Insulin = 2 });

        var again = (await ArriveAsync(uploads))[^1];

        again.After.Should().Be(again.Before);
    }

    /// <summary>The end counts what each of them says, however many arrive.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuspendedStatusesOneByOne_DatedByTheExpiredEnd_LowerNoInsulinOnBoard(bool bolusAtEight)
    {
        if (bolusAtEight)
            _storedBoluses.Add(new Bolus { Timestamp = FirstStatus.AddHours(8), Insulin = 2 });
        var late = string.Join(" | ", Enumerable.Range(1, 10).Select(h => $"26:{h:00} S{h}"));

        var arrivals = (await ArriveAsync($"0 S0 | 10 U10 | 25 U25 | {late}"))[3..];

        arrivals.Where(a => a.After < a.Before).Should().BeEmpty();
    }

    [Theory]
    [MemberData(
        nameof(DeviceStatusDecomposerUnsetSuspendedTests.OrdersAroundAnExpiry),
        MemberType = typeof(DeviceStatusDecomposerUnsetSuspendedTests))]
    public async Task ASuspendedStatusDatedInAnExpiredSuspension_NeverLowersInsulinOnBoard_InAnyOrderOfArrival(string uploads)
    {
        var arrivals = await ArriveAsync(uploads);
        _storedBoluses.Add(new Bolus { Timestamp = FirstStatus.AddHours(8), Insulin = 2 });
        arrivals.AddRange(await ArriveAsync(uploads));

        arrivals.Where(a => a.InsideAnExpired && a.Status[0] == 'S' && a.After < a.Before).Should().BeEmpty();
    }

    /// <summary>
    /// A delivering status lowers insulin on board only when one that said suspended was sent shortly before it, with or
    /// without a delivery recorded in the suspension.
    /// </summary>
    [Theory]
    [MemberData(
        nameof(DeviceStatusDecomposerUnsetSuspendedTests.OrdersAroundAnExpiry),
        MemberType = typeof(DeviceStatusDecomposerUnsetSuspendedTests))]
    public async Task ADeliveringStatus_NeverLowersInsulinOnBoardAfterAGap_InAnyOrderOfArrival(string uploads)
    {
        var arrivals = await ArriveAsync(uploads);
        _storedBoluses.Add(new Bolus { Timestamp = FirstStatus.AddHours(2), Insulin = 2 });
        arrivals.AddRange(await ArriveAsync(uploads));

        arrivals.Where(a => a.Status[0] == 'D' && a.After < a.Before).Should().BeEmpty();
    }

    [Fact]
    public async Task ASeries_WithholdsTheScheduledBasalOverAPumpSuspensionNoTempBasalCovers()
    {
        var suspendedFrom = SeriesFirstTick - 2 * Hour;
        var suspendedTo = SeriesFirstTick - Hour;

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, suspendedTo));
        var fromSpan = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: false);

        MockStateSpans.Hold(_stateSpans);
        _storedTempBasals.Add(new TempBasal
        {
            StartTimestamp = Utc(suspendedFrom),
            EndTimestamp = Utc(suspendedTo),
            Rate = 0,
            Origin = TempBasalOrigin.Suspended,
        });
        var fromTemp = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: false);

        fromTemp.Ticks[0].BasalIob.Should().BeLessThan(-0.1);
        fromSpan.Ticks.Select(t => t.BasalIob).Should().Equal(fromTemp.Ticks.Select(t => t.BasalIob));
    }

    private TempBasal ScheduledRateTemp(long from, long to) => new()
    {
        StartTimestamp = Utc(from),
        EndTimestamp = Utc(to),
        Rate = 1.0,
        Origin = TempBasalOrigin.Algorithm,
    };

    [Fact]
    public async Task AnOpenPumpSuspension_EndsAtALaterDelivery_AsIfItsResumeHadArrived()
    {
        var now = NowMills;
        var suspendedFrom = now - 2 * Hour;
        _storedTempBasals.Add(ScheduledRateTemp(now - Hour, now));

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, null));
        var open = await NewReader().ReadTotalAsync(now, live: false);

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, now - Hour));
        var resumed = await NewReader().ReadTotalAsync(now, live: false);

        resumed.Iob.BasalIob.Should().BeLessThan(-0.1);
        open.Iob.BasalIob.Should().Be(resumed.Iob.BasalIob);
        open.Iob.Iob.Should().Be(resumed.Iob.Iob);
    }

    [Fact]
    public async Task AnOpenPumpSuspension_WithNoLaterDelivery_WithholdsTheScheduledBasalToNow()
    {
        var now = NowMills;
        var suspendedFrom = now - 2 * Hour;

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, null));
        var open = await NewReader().ReadTotalAsync(now, live: false);

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, now));
        var toNow = await NewReader().ReadTotalAsync(now, live: false);

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, now - Hour));
        var forAnHour = await NewReader().ReadTotalAsync(now, live: false);

        open.Iob.BasalIob.Should().Be(toNow.Iob.BasalIob);
        open.Iob.BasalIob.Should().BeLessThan(forAnHour.Iob.BasalIob!.Value - 0.1);
    }

    [Fact]
    public async Task ASeries_EndsAnOpenPumpSuspensionAtALaterDelivery()
    {
        var suspendedFrom = SeriesFirstTick - 2 * Hour;
        _storedTempBasals.Add(ScheduledRateTemp(SeriesFirstTick - Hour, SeriesFirstTick + Hour));

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, null));
        var open = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: false);

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, SeriesFirstTick - Hour));
        var resumed = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: false);

        resumed.Ticks[0].BasalIob.Should().BeLessThan(-0.1);
        open.Ticks.Select(t => t.BasalIob).Should().Equal(resumed.Ticks.Select(t => t.BasalIob));
    }

    [Fact]
    public async Task ASeries_WithNoLaterDelivery_WithholdsTheScheduledBasalThroughAnOpenPumpSuspension()
    {
        var suspendedFrom = SeriesFirstTick - 2 * Hour;

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, null));
        var open = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: false);

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, Series.LastTick));
        var throughTheSeries = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: false);

        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(suspendedFrom, SeriesFirstTick - Hour));
        var forAnHour = await NewReader().ReadSeriesAsync(Series, Series.LastTick, readCarbs: false);

        open.Ticks.Select(t => t.BasalIob).Should().Equal(throughTheSeries.Ticks.Select(t => t.BasalIob));
        open.Ticks[^1].BasalIob.Should().BeLessThan(forAnHour.Ticks[^1].BasalIob!.Value - 0.1);
    }

    [Fact]
    public async Task PumpSuspensionThatEndedBeforeTheInsulinWindow_HasNoIob()
    {
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(NowMills - 28 * Hour, NowMills - 26 * Hour));

        var current = await Live(NewReader());

        current.Inputs.Suspensions.Until(NowMills).Should().ContainSingle();
        current.HasIob.Should().BeFalse();
    }

    private static readonly long Edge = SeriesFirstTick;
    private static readonly long EdgeNow = Edge + 24 * Hour;

    /// <summary>With a DIA of 4 hours: 12 for the longest extended bolus, and its action.</summary>
    private static readonly long InsulinWholeFrom = Edge + 16 * Hour;

    private void Clamp()
    {
        _reads = new CategoryReadContext();
        _reads.ClampMemberHistory();
        _edge = Utc(Edge);
        _time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(EdgeNow));
    }

    /// <summary>At 10 g an hour the meal is on board for 10 hours and 20 minutes, 21 hours and 20 minutes after the edge.</summary>
    [Fact]
    public async Task ForAClampedReader_AMealFromBeforeTheInsulinIsWhole_LeavesNoCobWhileItIsOnBoard()
    {
        _carbsPerHour = 10;
        _storedCarbs.Add(new CarbIntake { Timestamp = Utc(Edge + 11 * Hour), Carbs = 100 });
        _storedCarbs.Add(new CarbIntake { Timestamp = Utc(Edge + 20 * Hour), Carbs = 60 });
        Clamp();
        var window = new IobCobSeriesWindow(InsulinWholeFrom, EdgeNow, 30 * Minute);

        var ticks = (await NewReader().ReadSeriesAsync(window, EdgeNow, readCarbs: true)).Ticks;

        ticks.Where(t => t.Cob is not null).Select(t => t.Mills).Should().Equal(
            ticks.Select(t => t.Mills).Where(t => t >= Edge + 21.5 * Hour));
        ticks[^1].Cob.Should().BeGreaterThan(0);
        foreach (var tick in ticks)
            ((await NewReader().ReadTotalAsync(tick.Mills, live: false)).Cob?.Cob).Should().Be(tick.Cob);
    }

    [Theory]
    [InlineData(NarrowedReaders.ClampedMember, false)]
    [InlineData(NarrowedReaders.Share, false)]
    [InlineData(NarrowedReaders.FullHistoryShare, true)]
    public async Task OnlyAReaderWithAnEdge_GetsNoValueAfterIt(string reader, bool known)
    {
        _reads = NarrowedReaders.Context(reader);
        _edge = Utc(Edge);
        _time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(EdgeNow));
        _storedBoluses.Add(new Bolus { Timestamp = Utc(Edge + Minute), Insulin = 3 });

        var (reading, tick) = await ReadSoonAfterTheEdgeAsync();

        (reading.Iob.Iob is not null, tick.Iob is not null).Should().Be((known, known));
    }

    private async Task<(IobCobReading Reading, IobCobTick Tick)> ReadSoonAfterTheEdgeAsync()
    {
        var window = new IobCobSeriesWindow(Edge + Hour, Edge + Hour, 5 * Minute);
        return (await NewReader().ReadTotalAsync(Edge + Hour, live: false),
            (await NewReader().ReadSeriesAsync(window, EdgeNow, readCarbs: true)).Ticks.Single());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(17, true)]
    public async Task ForAClampedReader_TheBolusIobBesideADevicesValue_IsLeftOutWhileHiddenInsulinCouldAct(int hoursAfterEdge, bool known)
    {
        Clamp();
        var at = Edge + hoursAfterEdge * Hour;
        _snapshots.Add(new ApsSnapshot { AidAlgorithm = AidAlgorithm.Trio, Timestamp = Utc(at), Iob = 2.5, Cob = 20 });
        _storedBoluses.Add(new Bolus { Timestamp = Utc(at - 30 * Minute), Insulin = 1 });

        var reading = await NewReader().ReadTotalAsync(at, live: false);

        reading.Iob.Iob.Should().Be(2.5);
        (reading.Iob.TreatmentIob > 0).Should().Be(known);
    }

    private void HideJustBeforeTheEdge(string hidden)
    {
        var start = Utc(Edge - Minute);
        switch (hidden)
        {
            case "bolus":
                _storedBoluses.Add(new Bolus { Timestamp = start, Insulin = 10 });
                break;
            case "extended bolus":
                _storedBoluses.Add(new Bolus { Timestamp = start, Insulin = 24, BolusType = Nocturne.Core.Models.V4.BolusType.Square, Duration = 720 });
                break;
            case "temp basal":
                _storedTempBasals.Add(new TempBasal
                {
                    StartTimestamp = start,
                    EndTimestamp = start.AddHours(12),
                    Rate = 5,
                    ScheduledRate = 1,
                    Origin = TempBasalOrigin.Manual,
                });
                break;
            case "meal":
                _storedCarbs.Add(new CarbIntake { Timestamp = start, Carbs = 100 });
                break;
        }
    }

    /// <summary>A bolus and a meal the clamp shows: the meal at the hour given after the edge.</summary>
    private void ShowABolusAndAMeal(double mealHour)
    {
        _storedBoluses.Add(new Bolus { Timestamp = Utc(Edge + 15 * Hour), Insulin = 3 });
        _storedCarbs.Add(new CarbIntake { Timestamp = Utc(Edge + (long)(mealHour * Hour)), Carbs = 90 });
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("bolus")]
    [InlineData("extended bolus")]
    [InlineData("temp basal")]
    [InlineData("meal")]
    public async Task ForAClampedReader_ACalculatedValueIsTheOwnersOrNone_InEveryRead(string hidden)
    {
        HideJustBeforeTheEdge(hidden);
        ShowABolusAndAMeal(mealHour: 15.5);
        var window = new IobCobSeriesWindow(Edge - Hour, EdgeNow, 30 * Minute);

        var owner = (await NewReader().ReadSeriesAsync(window, EdgeNow, readCarbs: true)).Ticks;
        Clamp();
        var clamped = (await NewReader().ReadSeriesAsync(window, EdgeNow, readCarbs: true)).Ticks;
        var chart = (await ChartAsync(window.FirstTick, window.LastTick - window.FirstTick, intervalMinutes: 30)).IobSeries;

        clamped.Where(t => t.Iob is not null).Select(t => t.Mills).Should().Equal(
            owner.Select(t => t.Mills).Where(t => t >= InsulinWholeFrom), "when a value starts tells nothing of what is hidden");
        clamped.Where(t => t.Cob is not null).Select(t => t.Mills).Should().Equal(
            owner.Select(t => t.Mills).Where(t => t > Edge + 21.5 * Hour), "insulin that may be hidden delays the meal at 15.5 hours");
        foreach (var (theirs, own) in clamped.Zip(owner))
        {
            if (theirs.Iob is not null)
                theirs.Iob.Should().Be(own.Iob, "at {0} hours", (own.Mills - Edge) / (double)Hour);
            if (theirs.Cob is not null)
                theirs.Cob.Should().Be(own.Cob, "at {0} hours", (own.Mills - Edge) / (double)Hour);

            var reading = await NewReader().ReadTotalAsync(theirs.Mills, live: false);
            reading.Iob.Iob.Should().Be(theirs.Iob);
            (reading.Cob?.Cob).Should().Be(theirs.Cob);
            reading.IobMissingSettings.Should().BeNull("the reason is another");
        }
        chart.Where(p => p.Value is not null).Select(p => (p.Timestamp, p.Value)).Should().Equal(
            clamped.Where(t => t.Iob is not null).Select(t => (t.Mills, t.Iob)));
    }

    [Fact]
    public async Task ForAClampedReader_AMealAfterTheInsulinIsWhole_CountsAtOnce()
    {
        ShowABolusAndAMeal(mealHour: 16);
        Clamp();

        var ticks = (await NewReader().ReadSeriesAsync(
            new IobCobSeriesWindow(InsulinWholeFrom, EdgeNow, 30 * Minute), EdgeNow, readCarbs: true)).Ticks;

        ticks.Should().OnlyContain(t => t.Cob != null);
        ticks[1].Cob.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task ForAClampedReader_ADevicesOwnValueStands()
    {
        Clamp();
        var at = Edge + Hour;
        _snapshots.Add(new ApsSnapshot { AidAlgorithm = AidAlgorithm.Trio, Timestamp = Utc(at), Iob = 2.5, Cob = 20 });
        _seriesAps
            .Setup(r => r.GetIobCobPointsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([SeriesPoints.Aps(Utc(at), 2.5, 20)]);

        var (reading, tick) = await ReadBothAsync(at);

        (reading.Iob.Iob, reading.Cob!.Cob).Should().Be((2.5, 20));
        (tick.Iob, tick.Cob).Should().Be((2.5, 20));
    }

    [Fact]
    public async Task ForAClampedReader_TheChartNamesAMissingActionTime_OnlyWhereItIsTheReason()
    {
        Clamp();
        _dia = null;
        _storedBoluses.Add(new Bolus { Timestamp = Utc(Edge + 19 * Hour), Insulin = 3 });

        (await ChartAsync(Edge, 19 * Hour)).IobMissingSettings.Should().BeNull();
        (await ChartAsync(Edge, 24 * Hour)).IobMissingSettings.Should().Equal([MissingTherapySetting.InsulinActionTime], "8 hours stand in for the action time after the 12");
    }
}
