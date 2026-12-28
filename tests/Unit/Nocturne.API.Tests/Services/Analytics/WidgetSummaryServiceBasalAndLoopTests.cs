using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Profiles.Resolvers;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// The current basal, the newest loop cycle, and what stands behind the IOB and COB of the widget summary. A clock
/// face shows the same basal.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WidgetSummaryServiceBasalAndLoopTests : IDisposable
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;

    /// <summary>Noon UTC, which is 23:00 in Sydney and 07:00 in New York.</summary>
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly long NowMills = Now.ToUnixTimeMilliseconds();

    private readonly List<ApsSnapshot> _cycles = [];
    private readonly List<Entry> _entries = [];
    private readonly List<TempBasal> _temps = [];
    private readonly List<BasalInjection> _doses = [];
    private readonly Mock<ITempBasalRepository> _tempStore = new();
    private readonly Mock<IBasalInjectionRepository> _doseStore = new();
    private readonly Mock<IApsSnapshotRepository> _aps = new();
    private readonly Mock<IBasalScheduleRepository> _schedules = new();
    private readonly Mock<IPatientRecordRepository> _patient = new();
    private readonly Mock<IActiveProfileResolver> _activeProfile = ActiveProfileResolverMock.WithDefault();
    private readonly Mock<ITrackerRepository> _trackers = new();
    private readonly Mock<IEngineAlarmRelay> _alarms = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private StateSpan[] _spans = [];
    private bool _newestCycleReadFails;
    private IobResult _iob = new() { Iob = 0 };
    private CobResult _cob = new();

    public WidgetSummaryServiceBasalAndLoopTests()
    {
        _aps
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool descending, CancellationToken _) =>
                _newestCycleReadFails && from is null
                    ? throw new InvalidOperationException("boom")
                    : _cycles
                    .Where(c => (from is null || c.Timestamp >= from) && (to is null || c.Timestamp <= to))
                    .OrderBy(c => descending ? -c.Timestamp.Ticks : c.Timestamp.Ticks)
                    .Take(limit)
                    .ToList());
        _tempStore
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                _temps.Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to).ToList());
        _doseStore
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _doses.ToList());
        Active(new ProfileSpan("Default", NowMills - 24 * Hour, null, null));
    }

    public void Dispose() => _cache.Dispose();

    private static DateTime Utc(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;

    private void Active(ProfileSpan span) =>
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, CancellationToken _) => [span with { StartMills = from, EndMills = to }]);

    private void Schedule(string profile, params (int Hour, double Rate)[] entries) =>
        ScheduleAtSeconds(profile, [.. entries.Select(e => (e.Hour * 3600, e.Rate))]);

    private void ScheduleAtSeconds(string profile, params (int Second, double Rate)[] entries) =>
        _schedules
            .Setup(r => r.GetByProfileNameAsync(profile, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new BasalSchedule
                {
                    ProfileName = profile,
                    Timestamp = Utc(NowMills - 30 * 24 * Hour),
                    Entries = [.. entries.Select(e => new ScheduleEntry
                    {
                        Time = $"{e.Second / 3600:00}:{e.Second / 60 % 60:00}", TimeAsSeconds = e.Second, Value = e.Rate,
                    })],
                },
            ]);

    private static TempBasal Temp(
        int startMinutesAgo, int? endsInMinutes, double? rate, TempBasalOrigin origin = TempBasalOrigin.Algorithm,
        double? scheduledRate = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            StartTimestamp = Utc(NowMills - startMinutesAgo * Minute),
            EndTimestamp = endsInMinutes is { } end ? Utc(NowMills + end * Minute) : null,
            Rate = rate,
            ScheduledRate = scheduledRate,
            Origin = origin,
        };

    private static ApsSnapshot Cycle(
        int minutesAgo, bool enacted = false, double? rate = null, int? duration = null, double? bolus = null,
        AidAlgorithm algorithm = AidAlgorithm.Trio) =>
        new()
        {
            Timestamp = Utc(NowMills - minutesAgo * Minute),
            AidAlgorithm = algorithm,
            Enacted = enacted,
            EnactedRate = rate,
            EnactedDuration = duration,
            EnactedBolusVolume = bolus,
        };

    private async Task<V4SummaryResponse> SummaryAsync(
        IBasalSegmentService? segments = null, bool isShare = false, bool includePredictions = false,
        SummaryAlarmViewer? alarmViewer = null)
    {
        var time = new FakeTimeProvider(Now);
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(_entries);
        _trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var reader = new Mock<IIobCobReader>();
        reader
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new IobCobReading(
                _iob, _cob, new IobCobInputs([], _temps, [new CarbIntake()], PumpSuspensions.Of(_spans)))
            {
                InsulinInWindow = true,
            });
        reader
            .Setup(r => r.ReadDeviceTotalsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new IobCobReading(
                new IobResult { Iob = 0 }, null, new IobCobInputs([], _temps, [], PumpSuspensions.None)));

        var delivery = Delivery(time, segments);
        var service = new WidgetSummaryService(
            entries.Object,
            Mock.Of<ICanonicalGlucoseService>(),
            Mock.Of<Nocturne.API.Services.Glucose.IPrimaryCgm>(),
            reader.Object,
            delivery,
            CurrentBasalReaders.Over(delivery, _aps.Object, isShare),
            _trackers.Object,
            _alarms.Object,
            Mock.Of<IGlucoseStatusClassifier>(),
            Mock.Of<IAlertRepository>(),
            Mock.Of<ITargetRangeResolver>(),
            Mock.Of<ICategoryReadContext>(c => c.IsShare == isShare),
            time,
            NullLogger<WidgetSummaryService>.Instance);

        return await service.GetSummaryAsync(includePredictions: includePredictions, alarmViewer: alarmViewer);
    }

    private InsulinDeliveryReader Delivery(TimeProvider time, IBasalSegmentService? segments) =>
        InsulinDeliveryReaders.Over(
            tempBasals: _tempStore.Object,
            basalInjections: _doseStore.Object,
            time: time,
            stateSpans: MockStateSpans.With(_spans).Object,
            basalSegments: segments ?? new BasalSegmentService(
                _activeProfile.Object, _schedules.Object, Mock.Of<ITherapySettingsRepository>(), _patient.Object,
                new ProfileVersionCache(TestTenantCache.Create(_cache))));

    /// <summary>The basal a clock face shows over the same stores.</summary>
    private async Task<ClockBasalDto?> ClockAsync(IBasalSegmentService? segments = null, bool isShare = false)
    {
        var time = new FakeTimeProvider(Now);
        var service = new ClockFaceDataService(
            Mock.Of<IIobCobReader>(),
            CurrentBasalReaders.Over(Delivery(time, segments), _aps.Object, isShare),
            Mock.Of<IChartDataService>(),
            Mock.Of<ISensorGlucoseRepository>(),
            Mock.Of<IStatisticsService>(),
            _trackers.Object,
            new ConfigurationBuilder().Build(),
            time,
            NullLogger<ClockFaceDataService>.Instance);
        var face = new ClockFaceConfig { Rows = [new ClockRow { Elements = [new ClockElement { Type = "basal" }] }] };

        return (await service.ReadAsync(face, new HashSet<string> { Scope.TreatmentsRead }, CancellationToken.None)).Basal;
    }

    public enum BasalCase
    {
        Nothing, ScheduleOnly, Record, RecordWithNoRate, RecordThatEnded, SuspendedRecord, RecordUnderASuspension,
        SuspensionAlone, EnactedTemp, EnactedTempUnderASuspension, TwoSources, TwoSourcesUnderASuspension,
        RecordThatEndedWithNoSchedule, SuspensionOfTenHours, SwitchWithAPercentage, Override, OverrideUnderARecord,
        InjectionWithNoSchedule, InjectionWithASchedule,
    }

    private void Arrange(BasalCase basal)
    {
        if (basal is not (BasalCase.Nothing or BasalCase.RecordThatEndedWithNoSchedule or BasalCase.InjectionWithNoSchedule))
            Schedule("Default", (0, 0.8));

        switch (basal)
        {
            case BasalCase.Record or BasalCase.RecordUnderASuspension or BasalCase.OverrideUnderARecord:
                _temps.Add(Temp(30, 20, 1.4));
                break;
            case BasalCase.RecordWithNoRate:
                _temps.Add(Temp(30, 20, null));
                break;
            case BasalCase.RecordThatEnded or BasalCase.RecordThatEndedWithNoSchedule:
                _temps.Add(Temp(40, -10, 1.4));
                break;
            case BasalCase.SuspendedRecord:
                _temps.Add(Temp(30, 20, 0, TempBasalOrigin.Suspended));
                break;
            case BasalCase.EnactedTemp or BasalCase.EnactedTempUnderASuspension:
                _cycles.Add(Cycle(10, enacted: true, rate: 1.4, duration: 30));
                break;
            case BasalCase.TwoSources or BasalCase.TwoSourcesUnderASuspension:
                foreach (var (device, start, rate) in new[] { ("pump", 50, 0.6), ("pump", 25, 0.7), ("mirror", 30, 2.1) })
                {
                    var temp = Temp(start, 20, rate);
                    temp.Device = device;
                    _temps.Add(temp);
                }
                break;
            case BasalCase.SuspensionOfTenHours:
                _spans = [MockStateSpans.Suspension(NowMills - 10 * Hour, null)];
                break;
            case BasalCase.SwitchWithAPercentage:
                Active(new ProfileSpan("Default", 0, null, new CircadianAdjustment(150, 0)));
                break;
            case BasalCase.InjectionWithNoSchedule or BasalCase.InjectionWithASchedule:
                _doses.Add(new BasalInjection { Timestamp = Utc(NowMills - 9 * Hour), Units = 18 });
                break;
        }

        if (basal is BasalCase.Override or BasalCase.OverrideUnderARecord)
            _spans = [HalvingOverride()];

        if (basal is BasalCase.SuspensionAlone or BasalCase.RecordUnderASuspension
            or BasalCase.EnactedTempUnderASuspension or BasalCase.TwoSourcesUnderASuspension)
        {
            _spans = [MockStateSpans.Suspension(NowMills - 15 * Minute, null)];
        }
    }

    private static StateSpan HalvingOverride(long? end = null) => new()
    {
        Category = StateSpanCategory.Override,
        StartTimestamp = Utc(NowMills - Hour),
        EndTimestamp = end is { } mills ? Utc(mills) : null,
        Metadata = new Dictionary<string, object> { ["insulinNeedsScaleFactor"] = 0.5 },
    };

    [Theory]
    [InlineData(BasalCase.Nothing, null, null)]
    [InlineData(BasalCase.ScheduleOnly, 0.8, 0.8)]
    [InlineData(BasalCase.Record, 1.4, 0.8)]
    [InlineData(BasalCase.RecordWithNoRate, null, null)]
    [InlineData(BasalCase.RecordThatEnded, 0.8, 0.8)]
    [InlineData(BasalCase.RecordThatEndedWithNoSchedule, null, null)]
    [InlineData(BasalCase.SuspendedRecord, 0.0, 0.8)]
    [InlineData(BasalCase.RecordUnderASuspension, 1.4, 0.8)]
    [InlineData(BasalCase.SuspensionAlone, 0.0, 0.8)]
    [InlineData(BasalCase.SuspensionOfTenHours, 0.0, 0.8)]
    [InlineData(BasalCase.EnactedTemp, 1.4, 0.8)]
    [InlineData(BasalCase.EnactedTempUnderASuspension, 0.0, 0.8)]
    [InlineData(BasalCase.TwoSources, 0.7, 0.8)]
    [InlineData(BasalCase.TwoSourcesUnderASuspension, 0.7, 0.8)]
    [InlineData(BasalCase.SwitchWithAPercentage, 1.2, 1.2)]
    [InlineData(BasalCase.Override, 0.4, 0.4)]
    [InlineData(BasalCase.OverrideUnderARecord, 1.4, 0.4)]
    [InlineData(BasalCase.InjectionWithNoSchedule, null, null)]
    [InlineData(BasalCase.InjectionWithASchedule, 0.8, 0.8)]
    public async Task TheSummaryAndTheClock_GiveOneBasal(BasalCase basal, double? rate, double? scheduledRate)
    {
        Arrange(basal);

        var summary = await SummaryAsync();
        var clock = await ClockAsync();

        (summary.Basal?.Rate).Should().Be(rate);
        (summary.Basal?.ScheduledRate).Should().Be(scheduledRate);
        (clock?.Rate).Should().Be(rate);
        (clock?.ScheduledRate).Should().Be(scheduledRate);
        (clock?.Origin).Should().Be(summary.Basal?.Origin);
        (summary.BasalInjection is not null).Should().Be(_doses.Count > 0);
    }

    [Theory]
    [InlineData(0.025, 0.025)]
    [InlineData(1.125, 1.125)]
    [InlineData(0.1349, 0.135)]
    public async Task ARate_KeepsTheStepsOfThePump_OnBoth(double recorded, double shown)
    {
        _temps.Add(Temp(10, 20, recorded, scheduledRate: recorded));

        var summary = (await SummaryAsync()).Basal!;
        var clock = (await ClockAsync())!;

        summary.Rate.Should().Be(shown);
        summary.ScheduledRate.Should().Be(shown);
        clock.Rate.Should().Be(shown);
        clock.ScheduledRate.Should().Be(shown);
    }

    [Fact]
    public async Task AFailedReadOfTheNewestCycle_IsNotTheSchedule_ForATenantWithNoPumpRecords()
    {
        Schedule("Default", (0, 0.8));
        _newestCycleReadFails = true;

        var summary = await SummaryAsync();
        var clock = () => ClockAsync();

        summary.Basal.Should().BeNull();
        summary.Loop.Should().BeNull();
        summary.IobKnown.Should().BeTrue();
        await clock.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(BasalCase.Record, 1.4)]
    [InlineData(BasalCase.RecordThatEnded, 0.8)]
    [InlineData(BasalCase.SuspensionAlone, 0.0)]
    public async Task AFailedReadOfTheNewestCycle_LeavesTheBasalOfAPumpsRecords(BasalCase basal, double rate)
    {
        Arrange(basal);
        _newestCycleReadFails = true;

        (await SummaryAsync()).Basal!.Rate.Should().Be(rate);
        (await ClockAsync())!.Rate.Should().Be(rate);
    }

    /// <summary>
    /// The source with more records in the 48 hours read ranks first. A shorter or a longer window ranks the mirror first.
    /// </summary>
    [Fact]
    public async Task AClock_RanksTwoSources_OverTheWindowTheSummaryReads()
    {
        foreach (var (device, start, end, rate) in new[]
                 {
                     ("pump", 25, 20, 0.7), ("pump", 46 * 60, -45 * 60, 0.6), ("pump", 47 * 60, -46 * 60, 0.6),
                     ("mirror", 30, 20, 2.1), ("mirror", 50, -30, 2.1),
                     ("mirror", 49 * 60, -48 * 60, 2.1), ("mirror", 50 * 60, -49 * 60, 2.1),
                 })
        {
            var temp = Temp(start, end, rate);
            temp.Device = device;
            _temps.Add(temp);
        }

        (await ClockAsync())!.Rate.Should().Be(0.7);
    }

    [Theory]
    [InlineData(BasalCase.Record)]
    [InlineData(BasalCase.RecordThatEnded)]
    [InlineData(BasalCase.SuspensionAlone)]
    public async Task AClock_ReadsNoLoopCycles_ForATenantWhosePumpReportsItsBasal(BasalCase basal)
    {
        Arrange(basal);

        await ClockAsync();

        _aps.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(BasalCase.Nothing, null)]
    [InlineData(BasalCase.ScheduleOnly, null)]
    [InlineData(BasalCase.Record, 1.4)]
    [InlineData(BasalCase.RecordWithNoRate, null)]
    [InlineData(BasalCase.RecordThatEnded, null)]
    [InlineData(BasalCase.SuspendedRecord, 0.0)]
    [InlineData(BasalCase.RecordUnderASuspension, 1.4)]
    [InlineData(BasalCase.SuspensionAlone, null)]
    [InlineData(BasalCase.EnactedTemp, null)]
    [InlineData(BasalCase.EnactedTempUnderASuspension, null)]
    [InlineData(BasalCase.TwoSources, 0.7)]
    [InlineData(BasalCase.TwoSourcesUnderASuspension, 0.7)]
    public async Task AShare_IsServedTheOwnersRate_OrNone(BasalCase basal, double? expected)
    {
        Arrange(basal);

        var owner = (await SummaryAsync()).Basal;
        var share = (await SummaryAsync(isShare: true)).Basal;
        var clock = await ClockAsync(isShare: true);

        (clock?.Rate).Should().Be(expected);
        (clock?.ScheduledRate).Should().BeNull();
        share?.Rate.Should().Be(expected);
        (share is null).Should().Be(expected is null);
        if (share is not null)
        {
            share.Rate.Should().Be(owner!.Rate);
            share.Origin.Should().Be(owner.Origin);
            share.StartMills.Should().Be(owner.StartMills);
            share.EndMills.Should().Be(owner.EndMills);
            share.ScheduledRate.Should().BeNull();
            share.ProfileName.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(20, 20)]
    [InlineData(null, 30)]
    [InlineData(90, 30)]
    public async Task ASharesBasal_HoldsToItsEnd_AndNoLongerThanThirtyMinutes(int? endsInMinutes, int holdsMinutes)
    {
        _temps.Add(Temp(10, endsInMinutes, 1.4));

        (await SummaryAsync(isShare: true)).Basal!.HoldsUntilMills.Should().Be(NowMills + holdsMinutes * Minute);
    }

    [Fact]
    public async Task AShare_ReadsNoScheduleNoTrackersAndNoAlarm_AndIsServedNoPredictions()
    {
        var segments = new Mock<IBasalSegmentService>(MockBehavior.Strict);
        _temps.Add(Temp(10, 20, 1.4));
        var cycle = Cycle(4);
        cycle.PredictedIobJson = "[120,118]";
        _cycles.Add(cycle);

        var summary = await SummaryAsync(
            segments.Object, isShare: true, includePredictions: true, alarmViewer: new SummaryAlarmViewer(null));

        summary.Basal!.Rate.Should().Be(1.4);
        summary.Loop.Should().NotBeNull();
        summary.Trackers.Should().BeEmpty();
        summary.Alarm.Should().BeNull();
        summary.AlarmKnown.Should().BeFalse();
        summary.Predictions.Should().BeNull();
        segments.VerifyNoOtherCalls();
        _trackers.VerifyNoOtherCalls();
        _alarms.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AShareWithNoDeviceTotals_HasAnUnknownIobAndCob_AndNoMissingSetting()
    {
        _iob = new IobResult { Iob = 1.2 };
        _temps.Add(Temp(10, 20, 1.4));

        var summary = await SummaryAsync(isShare: true);

        summary.IobKnown.Should().BeFalse();
        summary.IobDetail.Should().BeNull();
        summary.IobMissingSettings.Should().BeNull();
        summary.CobKnown.Should().BeFalse();
        summary.CobDetail.Should().BeNull();
        summary.CobMissingSettings.Should().BeNull();
    }

    [Fact]
    public async Task ARunningTempBasal_IsTheRate_BesideTheScheduleItReplaces()
    {
        Schedule("Default", (0, 0.8));
        _temps.Add(Temp(10, 20, 1.4));

        var basal = (await SummaryAsync()).Basal!;

        basal.Rate.Should().Be(1.4);
        basal.Origin.Should().Be(BasalDeliveryOrigin.Algorithm);
        basal.ScheduledRate.Should().Be(0.8);
        basal.ProfileName.Should().Be("Default");
        basal.StartMills.Should().Be(NowMills - 10 * Minute);
        basal.EndMills.Should().Be(NowMills + 20 * Minute);
        basal.HoldsUntilMills.Should().Be(NowMills + 20 * Minute);
    }

    [Theory]
    [InlineData(TempBasalOrigin.ExtendedBolus, true)]
    [InlineData(TempBasalOrigin.Manual, false)]
    public async Task AnExtendedBolusDeliveredAsATempBasal_IsServedUnderAnOriginInstalledWidgetsKnowAndNamedBesideIt(
        TempBasalOrigin stored, bool isExtendedBolus)
    {
        Schedule("Default", (0, 0.8));
        _temps.Add(Temp(10, 20, 2.5, stored));

        var basal = (await SummaryAsync()).Basal!;

        basal.Origin.Should().Be(BasalDeliveryOrigin.Manual);
        basal.IsExtendedBolus.Should().Be(isExtendedBolus);
        basal.Rate.Should().Be(2.5);
    }

    [Fact]
    public async Task ATempBasalThatReportsItsScheduledRate_KeepsIt()
    {
        Schedule("Default", (0, 0.8));
        _temps.Add(Temp(10, 20, 1.4, scheduledRate: 1.1));

        (await SummaryAsync()).Basal!.ScheduledRate.Should().Be(1.1);
    }

    [Fact]
    public async Task ATempBasalWithNoEnd_HasNone_AndHoldsForThirtyMinutes()
    {
        _temps.Add(Temp(10, null, 1.4));

        var basal = (await SummaryAsync()).Basal!;

        basal.Rate.Should().Be(1.4);
        basal.EndMills.Should().BeNull();
        basal.HoldsUntilMills.Should().Be(NowMills + 30 * Minute);
        basal.ScheduledRate.Should().BeNull("there is no schedule");
        basal.ProfileName.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATempBasalWithNoEnd_EndsWhereACopyWithNoRateDoes(bool isShare)
    {
        var copy = Temp(8, 5, null);
        copy.App = "AAPS";
        copy.Device = "loop";
        _temps.AddRange([Temp(10, null, 1.4), copy]);

        var basal = (await SummaryAsync(isShare: isShare)).Basal!;

        basal.Rate.Should().Be(1.4);
        basal.EndMills.Should().Be(NowMills + 5 * Minute);
        basal.HoldsUntilMills.Should().Be(NowMills + 5 * Minute);
    }

    [Fact]
    public async Task ATempBasalThatEnded_GivesWayToTheSchedule()
    {
        Schedule("Default", (0, 0.8));
        _temps.Add(Temp(40, -10, 1.4));

        var basal = (await SummaryAsync()).Basal!;

        basal.Rate.Should().Be(0.8);
        basal.Origin.Should().Be(BasalDeliveryOrigin.Inferred);
        basal.StartMills.Should().BeNull();
        basal.EndMills.Should().BeNull();
    }

    [Fact]
    public async Task ATempBasalThatEnded_WithNoSchedule_LeavesTheBasalUnknown()
    {
        _temps.Add(Temp(40, -10, 1.4));

        (await SummaryAsync()).Basal.Should().BeNull();
    }

    [Fact]
    public async Task ARunningTempBasalWithNoRate_LeavesTheBasalUnknown_NotTheSchedules()
    {
        Schedule("Default", (0, 0.8));
        _temps.Add(Temp(10, 20, null));

        (await SummaryAsync()).Basal.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABasal_HoldsNoLongerThanTheNextStepOfTheSchedule(bool underATemp)
    {
        _patient.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = "UTC" });
        ScheduleAtSeconds("Default", (0, 0.8), (12 * 3600 + 120, 1.0));
        if (underATemp)
            _temps.Add(Temp(10, 20, 1.4));

        var basal = (await SummaryAsync()).Basal!;

        basal.ScheduledRate.Should().Be(0.8);
        basal.HoldsUntilMills.Should().Be(NowMills + 2 * Minute - Minute / 2, "a schedule is read at the nearest minute");
    }

    [Fact]
    public async Task ABasal_HoldsNoLongerThanTheFirstOfTwoSteps()
    {
        _patient.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = "UTC" });
        ScheduleAtSeconds("Default", (0, 0.8), (12 * 3600 + 120, 1.0), (12 * 3600 + 600, 1.2));

        (await SummaryAsync()).Basal!.HoldsUntilMills.Should().Be(NowMills + 2 * Minute - Minute / 2);
    }

    [Fact]
    public async Task ABasal_HoldsNoLongerThanASwitchToAnotherProfile_OfTheSameRate()
    {
        Schedule("Default", (0, 0.8));
        Schedule("Weekend", (0, 0.8));
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, CancellationToken _) =>
                [new ProfileSpan("Default", from, NowMills + 10 * Minute, null), new ProfileSpan("Weekend", NowMills + 10 * Minute, to, null)]);

        var basal = (await SummaryAsync()).Basal!;

        (basal.ProfileName, basal.HoldsUntilMills).Should().Be(("Default", NowMills + 10 * Minute));
    }

    [Fact]
    public async Task ABasal_HoldsThroughAStepToTheSameRate()
    {
        _patient.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = "UTC" });
        ScheduleAtSeconds("Default", (0, 0.8), (12 * 3600 + 120, 0.8));

        (await SummaryAsync()).Basal!.HoldsUntilMills.Should().Be(NowMills + 30 * Minute);
    }

    [Fact]
    public async Task ABasal_HoldsNoLongerThanTheOverrideInForce()
    {
        Schedule("Default", (0, 0.8));
        _spans = [HalvingOverride(NowMills + 5 * Minute)];

        (await SummaryAsync()).Basal!.HoldsUntilMills.Should().Be(NowMills + 5 * Minute);
    }

    [Fact]
    public async Task ASuspendedPump_DeliversNothing_WithoutATempBasalRecord()
    {
        Schedule("Default", (0, 0.8));
        _spans = [MockStateSpans.Suspension(NowMills - 15 * Minute, null)];

        var basal = (await SummaryAsync()).Basal!;

        basal.Rate.Should().Be(0);
        basal.Origin.Should().Be(BasalDeliveryOrigin.Suspended);
        basal.ScheduledRate.Should().Be(0.8);
        basal.StartMills.Should().Be(NowMills - 15 * Minute);
        basal.EndMills.Should().BeNull();
    }

    /// <summary>The status after three days of silence ended the suspension a day after its start.</summary>
    [Fact]
    public async Task ASuspensionThatExpired_LeavesTheScheduledBasal()
    {
        Schedule("Default", (0, 0.8));
        using var fold = new PumpStatusFold();
        await fold.UploadAsync(Now.UtcDateTime.AddHours(-72), PumpStatusFold.Status(Now.UtcDateTime.AddHours(-72), true));
        _spans = await fold.UploadAsync(Now.UtcDateTime, PumpStatusFold.Status(Now.UtcDateTime, false));

        var basal = (await SummaryAsync()).Basal!;

        _spans.Should().ContainSingle().Which.EndMills.Should().Be(NowMills - 48 * Hour);
        basal.Rate.Should().Be(0.8);
        basal.Origin.Should().Be(BasalDeliveryOrigin.Inferred);
    }

    [Theory]
    [InlineData("Australia/Sydney", 0.9)]
    [InlineData("America/New_York", 1.0)]
    public async Task TheScheduledRate_IsReadInTheWearersTimeZone(string zone, double rate)
    {
        _patient.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = zone });
        Schedule("Default", (0, 0.8), (6, 1.0), (22, 0.9));

        (await SummaryAsync()).Basal!.Rate.Should().Be(rate);
    }

    [Theory]
    [InlineData("Weekend")]
    [InlineData("Weekend@@@@@1700000000000 (90%)@@@@@1700000900000")]
    public async Task ASwitchToAnotherProfile_GivesThatProfilesRateAndTheNameToShow(string profile)
    {
        Schedule("Default", (0, 0.8));
        Schedule(profile, (0, 0.6));
        Active(new ProfileSpan(profile, 0, null, null));

        var basal = (await SummaryAsync()).Basal!;

        basal.Rate.Should().Be(0.6);
        basal.ProfileName.Should().Be("Weekend");
    }

    [Fact]
    public async Task ASwitchWithAPercentage_ScalesTheScheduledRate()
    {
        Schedule("Default", (0, 0.8));
        Active(new ProfileSpan("Default", 0, null, new CircadianAdjustment(150, 0)));

        (await SummaryAsync()).Basal!.ScheduledRate.Should().Be(1.2);
    }

    [Fact]
    public async Task AnOverrideInForce_ScalesTheScheduledRate()
    {
        Schedule("Default", (0, 0.8));
        _spans = [HalvingOverride()];

        (await SummaryAsync()).Basal!.Rate.Should().Be(0.4);
    }

    [Fact]
    public async Task WithNoTherapySettingsAndNoPumpRecord_TheBasalIsUnknown_NotZero()
    {
        (await SummaryAsync()).Basal.Should().BeNull();
    }

    [Fact]
    public async Task AScheduleOfZero_IsZero()
    {
        Schedule("Default", (0, 0));

        (await SummaryAsync()).Basal!.Rate.Should().Be(0);
    }

    [Fact]
    public async Task AScheduleReadThatFails_LeavesTheBasalUnknown_AndTheRestOfTheSummary()
    {
        var failing = new Mock<IBasalSegmentService>();
        failing
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("boom"));
        _cycles.Add(Cycle(2));

        var summary = await SummaryAsync(failing.Object);
        var clock = () => ClockAsync(failing.Object);

        summary.Basal.Should().BeNull();
        await clock.Should().ThrowAsync<InvalidOperationException>("the web clock keeps its last values when the read fails");
        summary.IobKnown.Should().BeTrue();
        summary.Loop.Should().NotBeNull();
    }

    [Fact]
    public async Task TheNewestCommandOfALoop_IsTheTempThatRuns()
    {
        _cycles.AddRange(
            [Cycle(55, enacted: true, rate: 2.0, duration: 60), Cycle(10, enacted: true, rate: 0.3, duration: 30), Cycle(5)]);

        (await SummaryAsync()).Basal!.Rate.Should().Be(0.3);
    }

    [Fact]
    public async Task ALoopThatUploadsNoTempBasals_GivesTheTempItEnacted()
    {
        Schedule("Default", (0, 0.8));
        _cycles.Add(Cycle(10, enacted: true, rate: 1.4, duration: 30));
        _cycles.Add(Cycle(5));

        var basal = (await SummaryAsync()).Basal!;

        basal.Rate.Should().Be(1.4);
        basal.Origin.Should().Be(BasalDeliveryOrigin.Algorithm);
        basal.ScheduledRate.Should().Be(0.8);
        basal.StartMills.Should().Be(NowMills - 10 * Minute);
        basal.EndMills.Should().Be(NowMills + 20 * Minute);
    }

    [Fact]
    public async Task AnEnactedTempThatRanOut_GivesWayToTheSchedule()
    {
        Schedule("Default", (0, 0.8));
        _cycles.Add(Cycle(45, enacted: true, rate: 1.4, duration: 30));

        (await SummaryAsync()).Basal!.Rate.Should().Be(0.8);
    }

    [Fact]
    public async Task ACancelledTemp_DoesNotBringBackTheOneBeforeIt()
    {
        Schedule("Default", (0, 0.8));
        _cycles.Add(Cycle(10, enacted: true, rate: 1.4, duration: 30));
        _cycles.Add(Cycle(5, enacted: true, rate: 0, duration: 0));

        (await SummaryAsync()).Basal!.Rate.Should().Be(0.8);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ACancelFromAClockThatRunsAhead_IsNotARunningTempOfZero(int duration)
    {
        Schedule("Default", (0, 0.8));
        _cycles.Add(Cycle(-2, enacted: true, rate: 0, duration: duration));

        var basal = (await SummaryAsync()).Basal!;

        basal.Rate.Should().Be(0.8);
        basal.Origin.Should().Be(BasalDeliveryOrigin.Inferred);
    }

    /// <summary>A status of one minute ago that sends a 30 minute command of <paramref name="enactedMinutesAgo"/> again.</summary>
    private static ApsSnapshot Repeating(int enactedMinutesAgo, AidAlgorithm algorithm)
    {
        var cycle = Cycle(1, enacted: true, rate: 1.4, duration: 30, algorithm: algorithm);
        var command = $$"""{"timestamp":"{{Utc(NowMills - enactedMinutesAgo * Minute):yyyy-MM-ddTHH:mm:ssZ}}","rate":1.4,"duration":30,"received":true}""";
        if (algorithm == AidAlgorithm.Loop)
            cycle.LoopJson = $$"""{"enacted":{{command}}}""";
        else
            cycle.EnactedJson = command;
        return cycle;
    }

    [Theory]
    [InlineData(AidAlgorithm.Loop)]
    [InlineData(AidAlgorithm.Trio)]
    public async Task ACommandSentAgain_RunsFromTheTimeItWasEnacted(AidAlgorithm algorithm)
    {
        Schedule("Default", (0, 0.8));
        _cycles.Add(Repeating(10, algorithm));

        var summary = await SummaryAsync();

        summary.Basal!.Rate.Should().Be(1.4);
        summary.Basal.StartMills.Should().Be(NowMills - 10 * Minute);
        summary.Basal.EndMills.Should().Be(NowMills + 20 * Minute);
        summary.Loop!.Enacted!.Mills.Should().Be(NowMills - 10 * Minute);
        summary.Loop.EnactedUntilMills.Should().Be(NowMills + 5 * Minute);
    }

    [Theory]
    [InlineData(AidAlgorithm.Loop)]
    [InlineData(AidAlgorithm.Trio)]
    public async Task ACommandSentAgainAfterItRanOut_IsNotRunningAndNotJustEnacted(AidAlgorithm algorithm)
    {
        Schedule("Default", (0, 0.8));
        _cycles.Add(Repeating(40, algorithm));

        var summary = await SummaryAsync();

        summary.Basal!.Rate.Should().Be(0.8);
        summary.Basal.Origin.Should().Be(BasalDeliveryOrigin.Inferred);
        summary.Loop!.EnactedUntilMills.Should().BeLessThan(NowMills);
    }

    [Fact]
    public async Task ATempBasalRecordOlderThanADay_GivesWayToAnEnactedCommand()
    {
        Schedule("Default", (0, 0.8));
        _temps.Add(Temp(28 * 60, -27 * 60, 2.0));
        _cycles.Add(Cycle(5, enacted: true, rate: 1.4, duration: 30));

        var basal = (await SummaryAsync()).Basal!;

        (basal.Rate, basal.Origin).Should().Be((1.4, BasalDeliveryOrigin.Algorithm));
    }

    [Fact]
    public async Task ACycleStampedInTheFuture_DoesNotGiveTheRunningCommand()
    {
        Schedule("Default", (0, 0.8));
        _cycles.Add(Cycle(8, enacted: true, rate: 1.4, duration: 30));
        _cycles.Add(Cycle(3));
        _cycles.Add(Cycle(-180, enacted: true, rate: 3.0, duration: 30));

        (await SummaryAsync()).Basal!.Rate.Should().Be(1.4);
    }

    [Fact]
    public async Task ATempBasalRecordOfTheLastDay_OutranksAnEnactedCommand()
    {
        Schedule("Default", (0, 0.8));
        _temps.Add(Temp(20 * 60, -19 * 60, 2));
        _cycles.Add(Cycle(5, enacted: true, rate: 1.4, duration: 30));

        (await SummaryAsync()).Basal!.Rate.Should().Be(0.8);
    }

    [Fact]
    public async Task TheNewestCycle_IsTheLoop()
    {
        _cycles.Add(Cycle(12, algorithm: AidAlgorithm.Loop));
        var newest = Cycle(4, enacted: true, rate: 1.4, duration: 30, bolus: 0.3);
        newest.DataSource = "rockit";
        newest.EventualBg = 118;
        newest.Iob = 2.347;
        newest.Cob = 14.6;
        _cycles.Add(newest);

        var loop = (await SummaryAsync()).Loop!;

        loop.Algorithm.Should().Be(AidAlgorithm.Trio);
        loop.DataSource.Should().Be("rockit");
        loop.CycleMills.Should().Be(NowMills - 4 * Minute);
        loop.EnactedUntilMills.Should().Be(NowMills + 11 * Minute);
        loop.WarnFromMills.Should().Be(NowMills + 26 * Minute);
        loop.UrgentFromMills.Should().Be(NowMills + 56 * Minute);
        loop.EventualBg.Should().Be(118);
        loop.Iob.Should().Be(2.35);
        loop.Cob.Should().Be(15);
        loop.FailureReason.Should().BeNull();
        loop.Enacted.Should().BeEquivalentTo(new V4LoopEnacted
        {
            Mills = NowMills - 4 * Minute,
            Rate = 1.4,
            Duration = 30,
            BolusVolume = 0.3,
        });
    }

    [Fact]
    public async Task ACycleThatEnactedNothing_HasNoEnactedState()
    {
        _cycles.Add(Cycle(4, rate: 1.4, duration: 30));

        var loop = (await SummaryAsync()).Loop!;

        loop.EnactedUntilMills.Should().BeNull();
        loop.Enacted.Should().BeNull();
        loop.Iob.Should().BeNull();
        loop.Cob.Should().BeNull();
    }

    [Fact]
    public async Task ALoopCycleThatFailed_CarriesItsOwnReason()
    {
        var failed = Cycle(4, algorithm: AidAlgorithm.Loop);
        failed.LoopJson = """{"failureReason":"pump did not answer"}""";
        _cycles.Add(failed);

        var loop = (await SummaryAsync()).Loop!;

        loop.Failure.Should().Be(LoopFailureKind.Reported);
        loop.FailureReason.Should().Be("pump did not answer");
    }

    [Fact]
    public async Task ALoopCommandThePumpDidNotReceive_IsAFailureWithNoReason_AndNoRunningTemp()
    {
        Schedule("Default", (0, 0.8));
        var refused = Cycle(4, rate: 1.4, duration: 30, algorithm: AidAlgorithm.Loop);
        refused.LoopJson = """{"enacted":{"rate":1.4,"duration":30,"received":false}}""";
        _cycles.Add(refused);

        var summary = await SummaryAsync();

        summary.Loop!.Failure.Should().Be(LoopFailureKind.CommandNotReceived);
        summary.Loop.FailureReason.Should().BeNull();
        summary.Loop.Enacted.Should().BeNull();
        summary.Basal!.Rate.Should().Be(0.8);
    }

    [Theory]
    [InlineData(359, true)]
    [InlineData(361, false)]
    public async Task ACycleCounts_ForSixHours(int minutesAgo, bool counts)
    {
        _cycles.Add(Cycle(minutesAgo));

        ((await SummaryAsync()).Loop is not null).Should().Be(counts);
    }

    [Fact]
    public async Task ACycleStampedFarAhead_IsNotTheNewest()
    {
        _cycles.Add(Cycle(-600));
        _cycles.Add(Cycle(4));

        (await SummaryAsync()).Loop!.CycleMills.Should().Be(NowMills - 4 * Minute);
    }

    [Fact]
    public async Task ACalculatedFigure_HoldsFromTheTimeItWasCalculated()
    {
        _iob = new IobResult { Iob = 1.2, BasalIob = -0.256, ExtendedBolusCountedWhole = true };
        _cob = new CobResult { Cob = 12 };

        var summary = await SummaryAsync();

        summary.IobDetail.Should().BeEquivalentTo(new V4OnBoardDetail
        {
            Source = OnBoardSource.Calculated,
            BasalIob = -0.26,
            ExtendedBolusCountedWhole = true,
            HoldsUntilMills = NowMills + 30 * Minute,
        });
        summary.CobDetail.Should().BeEquivalentTo(new V4OnBoardDetail
        {
            Source = OnBoardSource.Calculated,
            HoldsUntilMills = NowMills + 10 * Minute,
        });
    }

    [Theory]
    [InlineData(AidAlgorithm.Loop, OnBoardSource.Algorithm)]
    [InlineData(null, OnBoardSource.Pump)]
    public async Task ADeviceFigure_NamesItsSourceAndHoldsAsLongAsTheDeviceRuleSays(AidAlgorithm? algorithm, OnBoardSource source)
    {
        _iob = new IobResult
        {
            Iob = 1.2,
            ReportedByDevice = true,
            DeviceAlgorithm = algorithm,
            Device = "phone",
            DeviceHoldsUntil = NowMills + 7 * Minute,
        };

        (await SummaryAsync()).IobDetail.Should().BeEquivalentTo(new V4OnBoardDetail
        {
            Source = source,
            Algorithm = algorithm,
            Device = "phone",
            HoldsUntilMills = NowMills + 7 * Minute,
        });
    }

    [Fact]
    public async Task ADevicesCob_HoldsAsLongAsTheDeviceRuleSays()
    {
        _cob = new CobResult { Cob = 12, ReportedByDevice = true, DeviceHoldsUntil = NowMills + 2 * Minute };

        (await SummaryAsync()).CobDetail!.HoldsUntilMills.Should().Be(NowMills + 2 * Minute);
    }

    [Fact]
    public async Task AFigureThatIsUnknown_HasNoSource()
    {
        _iob = new IobResult();
        _cob = null!;

        var summary = await SummaryAsync();

        summary.IobKnown.Should().BeFalse();
        summary.IobDetail.Should().BeNull();
        summary.CobKnown.Should().BeFalse();
        summary.CobDetail.Should().BeNull();
    }

    [Fact]
    public async Task TheAlarm_IsReadForTheCaller()
    {
        var viewer = Guid.NewGuid();
        var alarm = new V4AlarmState { Level = 1, Message = "High" };
        _alarms.Setup(a => a.DisplayedAlarmAsync(viewer, It.IsAny<CancellationToken>())).ReturnsAsync(alarm);

        var summary = await SummaryAsync(alarmViewer: new SummaryAlarmViewer(viewer));

        summary.Alarm.Should().BeSameAs(alarm);
        summary.AlarmKnown.Should().BeTrue();
    }

    [Fact]
    public async Task WithNoAlarm_TheAlarmIsKnownToBeNone()
    {
        var summary = await SummaryAsync(alarmViewer: new SummaryAlarmViewer(null));

        summary.Alarm.Should().BeNull();
        summary.AlarmKnown.Should().BeTrue();
    }

    [Fact]
    public async Task ACallerWhoMayNotReadAlerts_CausesNoReadOfThem()
    {
        var summary = await SummaryAsync();

        summary.AlarmKnown.Should().BeFalse();
        _alarms.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AFailedReadOfTheAlerts_LeavesTheAlarmUnknownAndTheRestServed()
    {
        _temps.Add(Temp(10, 20, 1.4));
        _alarms
            .Setup(a => a.DisplayedAlarmAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var summary = await SummaryAsync(alarmViewer: new SummaryAlarmViewer(null));

        summary.Alarm.Should().BeNull();
        summary.AlarmKnown.Should().BeFalse();
        summary.Basal!.Rate.Should().Be(1.4);
    }

    [Theory]
    [InlineData("Above", true)]
    [InlineData(null, false)]
    public async Task TheForecast_IsMarkedWhenItStartsFromAReadingPastTheSensorsRange(string? side, bool estimate)
    {
        var cycle = Cycle(4);
        cycle.PredictedIobJson = "[401,390]";
        cycle.EventualBg = 390;
        _cycles.Add(cycle);
        _entries.Add(new Entry { Mills = NowMills - 5 * Minute, Mgdl = 401, OutsideSensorRange = side });

        var summary = await SummaryAsync(includePredictions: true);

        summary.Predictions!.Values.Should().Equal(401, 390);
        summary.Predictions.IsEstimate.Should().Be(estimate);
        summary.Loop!.EventualBg.Should().Be(390);
        summary.Loop.EventualBgIsEstimate.Should().Be(estimate);
    }
}
