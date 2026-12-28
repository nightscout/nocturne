using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>
/// Under a profile switch with a percentage and a timeshift, a lookup at one time and every reader of a
/// range (the basal segments and the therapy timeline behind insulin and carbs on board) give one value.
/// </summary>
public sealed class SwitchedScheduleAgreementTests : IDisposable
{
    private const long Hour = 3_600_000;

    /// <summary>2024-01-15T00:00:00Z.</summary>
    private const long From = 1_705_276_800_000;
    private const long To = From + 48 * Hour;

    private readonly Mock<IActiveProfileResolver> _active = ActiveProfileResolverMock.WithDefault();
    private readonly Mock<IBasalScheduleRepository> _basal = new();
    private readonly Mock<ISensitivityScheduleRepository> _sensitivity = new();
    private readonly Mock<ICarbRatioScheduleRepository> _carbRatio = new();
    private readonly Mock<ITargetRangeScheduleRepository> _targets = new();
    private readonly Mock<ITherapySettingsRepository> _settings = new();
    private readonly IPatientRecordRepository _patient = Mock.Of<IPatientRecordRepository>();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly ProfileVersionCache _versions;

    public SwitchedScheduleAgreementTests()
    {
        _versions = new ProfileVersionCache(TestTenantCache.Create(_cache));
        _basal.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BasalSchedule { ProfileName = "Default", Entries = Schedule(1.0, 0.5) }]);
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SensitivitySchedule { ProfileName = "Default", Entries = Schedule(40, 60) }]);
        _carbRatio.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbRatioSchedule { ProfileName = "Default", Entries = Schedule(8, 12) }]);
        _targets.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TargetRangeSchedule { ProfileName = "Default", Entries = Ranges(80, 100) }]);
        _settings.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TherapySettings { ProfileName = "Default", Timezone = "Europe/Berlin", Dia = 5 }]);
    }

    public void Dispose() => _cache.Dispose();

    /// <param name="ownSchedules">Whether the switch carries schedules and a timezone of its own, or runs the stored ones.</param>
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(true, 12)]
    [InlineData(false, -12)]
    public async Task EveryReader_AppliesThePercentageTimeshiftAndTimezoneOfASwitch_AsTheLookupAtOneTimeDoes(
        bool ownSchedules, int timeshiftHours)
    {
        SwitchTo(new CircadianAdjustment(150, timeshiftHours * Hour), ownSchedules ? OwnSchedules() : null);
        var point = new BasalRateResolver(
            _basal.Object, _settings.Object, _patient, _active.Object, _versions, NullLogger<BasalRateResolver>.Instance);
        var sensitivity = new SensitivityResolver(
            _sensitivity.Object, _settings.Object, _patient, _active.Object, _versions, Mock.Of<IProfileActivationResolver>(),
            new FakeTimeProvider(), NullLogger<SensitivityResolver>.Instance);
        var carbRatio = new CarbRatioResolver(
            _carbRatio.Object, _settings.Object, _patient, _active.Object, _versions, NullLogger<CarbRatioResolver>.Instance);

        var range = await point.BuildResolverAsync(From, To);
        var segments = await new BasalSegmentService(_active.Object, _basal.Object, _settings.Object, _patient, _versions)
            .GetSegmentsAsync(From, To).ToListAsync();
        var timeline = await Timeline().BuildAsync(From, To);
        var lanes = await History().GetLanesAsync(From, To, loop: false, temporaryTargets: false);

        var rates = new List<double?>();
        var sensitivities = new List<double?>();
        var ratios = new List<double?>();
        for (var t = From; t < To; t += Hour)
        {
            var rate = await point.GetBasalRateAsync(t);
            rates.Add(rate);
            range(t).Should().Be(rate);
            segments.Single(s => s.StartMills <= t && t < s.EndMills).UnitsPerHour.Should().BeApproximately(rate!.Value, 1e-9);
            sensitivities.Add(await sensitivity.FindSensitivityAsync(t));
            ratios.Add(await carbRatio.GetCarbRatioAsync(t));
            timeline.SnapshotAt(t).FindSensitivityAt(t).Should().Be(sensitivities[^1]);
            timeline.SnapshotAt(t).CarbRatioAt(t).Should().Be(ratios[^1]);
            lanes.Sensitivity.Single(s => s.StartMills <= t && t < s.EndMills).Value
                .Should().BeApproximately(sensitivities[^1]!.Value, 1e-4);
            lanes.CarbRatio.Single(s => s.StartMills <= t && t < s.EndMills).Value.Should().BeApproximately(ratios[^1]!.Value, 1e-4);
        }

        rates.Distinct().Should().BeEquivalentTo(ownSchedules ? new double?[] { 3, 2.25 } : [1.5, 0.75]);
        sensitivities.Distinct().Should().BeEquivalentTo(ownSchedules ? new double?[] { 20 / 1.5, 20 } : [40 / 1.5, 40]);
        ratios.Distinct().Should().BeEquivalentTo(ownSchedules ? new double?[] { 4 / 1.5, 4 } : [8 / 1.5, 8]);
        rates.Should().NotEqual(await UnshiftedAsync(point, ownSchedules ? OwnSchedules() : null), "the timeshift moves the schedule");
    }

    /// <summary>
    /// The profile history draws each schedule in real time and lists it by the time of day; both give what a lookup
    /// gives, also across an edit of the schedules and a change of the timezone they are read in.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(true, 0)]
    [InlineData(false, -12)]
    public async Task TheHistory_GivesWhatALookupAtOneTimeGives_AcrossAnEditAndAChangeOfTimezone(
        bool ownSchedules, int timeshiftHours)
    {
        SwitchTo(new CircadianAdjustment(150, timeshiftHours * Hour), ownSchedules ? OwnSchedules(timezone: null) : null);
        _basal.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new BasalSchedule { ProfileName = "Default", Timestamp = Utc(From + 21 * Hour), Entries = Schedule(1.2, 0.8) },
            new BasalSchedule { ProfileName = "Default", Timestamp = Utc(From - Hour), Entries = Schedule(1.0, 0.5) },
        ]);
        _settings.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new TherapySettings { ProfileName = "Default", Timestamp = Utc(From + 30 * Hour), Timezone = "Asia/Tokyo" },
            new TherapySettings { ProfileName = "Default", Timestamp = Utc(From - Hour), Timezone = "Europe/Berlin" },
        ]);
        var basal = new BasalRateResolver(
            _basal.Object, _settings.Object, _patient, _active.Object, _versions, NullLogger<BasalRateResolver>.Instance);
        var targets = new TargetRangeResolver(
            _targets.Object, _settings.Object, _patient, _active.Object, _versions, NullLogger<TargetRangeResolver>.Instance);

        var lanes = await History().GetLanesAsync(From, To, loop: false, temporaryTargets: false);
        var versions = (await History().GetHistoryAsync(From, To)).Versions;
        var segments = await new BasalSegmentService(_active.Object, _basal.Object, _settings.Object, _patient, _versions)
            .GetSegmentsAsync(From, To).ToListAsync();
        var reported = (await Reports().GetForRangeAsync(From, To)).Single();

        for (var t = From; t < To; t += Hour)
        {
            var rate = (await basal.GetBasalRateAsync(t))!.Value;
            var range = await targets.FindBGTargetRangeAsync(t);
            segments.Single(s => s.StartMills <= t && t < s.EndMills).UnitsPerHour.Should().BeApproximately(rate, 1e-9);
            lanes.Basal.Single(s => s.StartMills <= t && t < s.EndMills).Value.Should().BeApproximately(rate, 1e-4);
            var lane = lanes.Targets.Single(s => s.StartMills <= t && t < s.EndMills);
            (lane.Value, lane.High!.Value).Should().Be(range!.Value);

            var version = versions.Single(v => v.StartMills <= t && t < v.EndMills);
            var second = ScheduleEntryTime.SecondsOfDay(t, TimeZoneHelper.GetTimeZoneInfoFromId(version.Timezone));
            version.Basal.Last(e => e.TimeAsSeconds <= second).Value.Should().BeApproximately(rate, 1e-4);
            var target = version.Targets.Last(e => e.TimeAsSeconds <= second);
            (target.Value, target.High!.Value).Should().Be(range.Value);
        }

        // A report lists the entries as written, with the switch's percentage beside them: those of the version in
        // force for most of the window, here the later one.
        var at = To - Hour;
        var local = ScheduleEntryTime.SecondsOfDay(at + timeshiftHours * Hour, TimeZoneHelper.GetTimeZoneInfoFromId("Asia/Tokyo"));
        (reported.Basal.Last(e => e.TimeAsSeconds <= local).Value * reported.Percentage!.Value / 100)
            .Should().BeApproximately((await basal.GetBasalRateAsync(at))!.Value, 1e-9);
        reported.Targets.Last(e => e.TimeAsSeconds <= local).Low.Should().Be((await targets.FindBGTargetRangeAsync(at))!.Value.Low);
        reported.BasalChanges.ChangeCount.Should().Be(ownSchedules ? 0 : 1);

        versions.Select(v => v.Timezone).Distinct().Should().Equal("Europe/Berlin", "Asia/Tokyo");
        versions.Should().HaveCount(ownSchedules ? 2 : 3);
    }

    /// <param name="dataSource">Where the versions come from: a hand-entered profile reads its first version there, any other its newest.</param>
    [Theory]
    [InlineData(null, 2.0, 70)]
    [InlineData(DataSources.ManualEntry, 1.0, 35)]
    public async Task BeforeTheFirstVersion_TheHistoryAndTheReports_ReadTheSchedulesInsulinOnBoardIsCalculatedFrom(
        string? dataSource, double basal, double sensitivity)
    {
        var first = From + 40 * Hour;
        _basal.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new BasalSchedule { ProfileName = "Default", DataSource = dataSource, Timestamp = Utc(To + Hour), Entries = Schedule(2.0, 2.0) },
            new BasalSchedule { ProfileName = "Default", DataSource = dataSource, Timestamp = Utc(first), Entries = Schedule(1.0, 1.0) },
        ]);
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new SensitivitySchedule { ProfileName = "Default", DataSource = dataSource, Timestamp = Utc(To + Hour), Entries = Schedule(70, 70) },
            new SensitivitySchedule { ProfileName = "Default", DataSource = dataSource, Timestamp = Utc(first), Entries = Schedule(35, 35) },
        ]);
        _active.Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", From, To, null)]);

        var segments = await new BasalSegmentService(_active.Object, _basal.Object, _settings.Object, _patient, _versions)
            .GetSegmentsAsync(From, To).ToListAsync();
        var timeline = await Timeline().BuildAsync(From, To);
        var history = await History().GetHistoryAsync(From, To);
        var lanes = await History().GetLanesAsync(From, To, loop: false, temporaryTargets: false);
        var reported = (await Reports().GetForRangeAsync(From, To)).Single();

        segments[0].UnitsPerHour.Should().Be(basal);
        timeline.SnapshotAt(From).FindSensitivityAt(From).Should().Be(sensitivity);
        history.Versions[0].Basal[0].Value.Should().Be(basal);
        history.Versions[0].Sensitivity[0].Value.Should().Be(sensitivity);
        lanes.Basal[0].Value.Should().Be(basal);
        lanes.Sensitivity[0].Value.Should().Be(sensitivity);
        reported.Basal[0].Value.Should().Be(basal);
        reported.Sensitivity[0].Value.Should().Be(sensitivity);
        history.Versions[^1].Basal[0].Value.Should().Be(1.0, "the first version is in force from its start");
    }

    [Fact]
    public async Task TheEndOfATimelineOfANamedProfile_ReadsTheVersionInForceThere()
    {
        _active.Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", From, To, null)]);
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(To - Hour, 70), Version(From - Hour, 35)]);

        var timeline = await Timeline().BuildAsync(From, To, "Default");

        timeline.SnapshotAt(To - 1).FindSensitivityAt(To - 1).Should().Be(70);

        static SensitivitySchedule Version(long from, double value) => new()
        {
            ProfileName = "Default",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime,
            Entries = [new ScheduleEntry { TimeAsSeconds = 0, Value = value }],
        };
    }

    private async Task<List<double?>> UnshiftedAsync(BasalRateResolver point, ProfileActivationSnapshot? ownSchedules)
    {
        _active.SetupActive(adjustment: new CircadianAdjustment(150, 0), schedules: ownSchedules);
        var rates = new List<double?>();
        for (var t = From; t < To; t += Hour)
            rates.Add(await point.GetBasalRateAsync(t));
        return rates;
    }

    private static DateTime Utc(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;

    private ActiveProfileSchedulesService Reports() => new(
        _active.Object, _basal.Object, _carbRatio.Object, _sensitivity.Object, _targets.Object, _versions);

    private ProfileHistoryService History()
    {
        var activations = new Mock<IProfileActivationResolver>();
        activations.Setup(a => a.GetRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).Returns(AsyncEnumerable.Empty<ResolvedProfileSegment>());
        return new ProfileHistoryService(
            _active.Object, activations.Object, _basal.Object, _carbRatio.Object, _sensitivity.Object,
            _targets.Object, _settings.Object, _patient, _versions,
            Mock.Of<IApsSnapshotRepository>(), Mock.Of<IStateSpanRepository>());
    }

    private TherapyTimelineResolver Timeline() => new(
        new TherapySettingsResolver(
            _settings.Object, Mock.Of<IPatientInsulinRepository>(), _patient, _active.Object, _versions, new FakeTimeProvider(),
            NullLogger<TherapySettingsResolver>.Instance),
        _active.Object, _settings.Object, _patient, _sensitivity.Object, _carbRatio.Object, _versions, NullLogger<TherapyTimelineResolver>.Instance);

    private void SwitchTo(CircadianAdjustment adjustment, ProfileActivationSnapshot? schedules)
    {
        _active.SetupActive(adjustment: adjustment, schedules: schedules);
        _active.Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", From, To, adjustment, schedules)]);
    }

    private static ProfileActivationSnapshot OwnSchedules(string? timezone = "America/New_York") => new()
    {
        Basal = Schedule(2.0, 1.5),
        Sensitivity = Schedule(20, 30),
        CarbRatio = Schedule(4, 6),
        Targets = Ranges(90, 110),
        Timezone = timezone,
    };

    private static List<ScheduleEntry> Schedule(double fromMidnight, double fromEvening) =>
        [new ScheduleEntry { TimeAsSeconds = 0, Value = fromMidnight }, new ScheduleEntry { TimeAsSeconds = 18 * 3600, Value = fromEvening }];

    private static List<TargetRangeEntry> Ranges(double fromMidnight, double fromEvening) =>
        [new TargetRangeEntry { TimeAsSeconds = 0, Low = fromMidnight, High = fromMidnight + 20 },
         new TargetRangeEntry { TimeAsSeconds = 18 * 3600, Low = fromEvening, High = fromEvening + 20 }];
}
