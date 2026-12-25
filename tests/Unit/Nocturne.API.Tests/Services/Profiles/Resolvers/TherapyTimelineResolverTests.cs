using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

public sealed class TherapyTimelineResolverTests : IDisposable
{
    private const long From = 1705305600000;
    private const long To = 1705348800000;
    private const long Middle = (From + To) / 2;

    private readonly Mock<ITherapySettingsResolver> _therapySettings = new();
    private readonly Mock<IActiveProfileResolver> _activeProfile = ActiveProfileResolverMock.WithDefault();
    private readonly Mock<ISensitivityScheduleRepository> _sensitivity = new();
    private readonly Mock<ICarbRatioScheduleRepository> _carbRatio = new();
    private readonly Mock<ITherapySettingsRepository> _settingsRepo = new();
    private readonly Mock<IPatientRecordRepository> _patientRecords = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly TherapyTimelineResolver _sut;

    public TherapyTimelineResolverTests()
    {
        _sut = new TherapyTimelineResolver(
            _therapySettings.Object,
            _activeProfile.Object,
            _settingsRepo.Object,
            _patientRecords.Object,
            _sensitivity.Object,
            _carbRatio.Object,
            new ProfileVersionCache(TestTenantCache.Create(_cache)),
            NullLogger<TherapyTimelineResolver>.Instance);
    }

    public void Dispose() => _cache.Dispose();

    private void SetupSpans(params ProfileSpan[] spans) =>
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync(spans);

    [Fact]
    public async Task BuildAsync_ReadsTheWindow_AndAStretchCoveringItAddsNoBoundary()
    {
        SetupSpans(new ProfileSpan("Rhys", From, To, null));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.Segments.Should().ContainSingle();
        _activeProfile.Verify(
            a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task BuildAsync_SplitsAtEachStretchEdgeInsideTheWindow()
    {
        SetupSpans(new ProfileSpan("Default", From, Middle, null), new ProfileSpan("Rhys", Middle, To, null));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.Segments.Select(s => (s.StartMills, s.EndMills)).Should().Equal((From, Middle), (Middle, To));
    }

    [Fact]
    public async Task BuildAsync_SplitsWhereANewVersionOfTheProfileTakesEffect_AndReadsEachVersionFromItsStart()
    {
        SetupSpans(new ProfileSpan("Rhys", From, To, null));
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            Sensitivity(Middle, 65),
            Sensitivity(From - 86_400_000, 35),
        ]);

        var timeline = await _sut.BuildAsync(From, To);

        timeline.Segments.Select(s => (s.StartMills, s.EndMills)).Should().Equal((From, Middle), (Middle, To));
        timeline.SnapshotAt(From).FindSensitivityAt(From).Should().Be(35);
        timeline.SnapshotAt(Middle).FindSensitivityAt(Middle).Should().Be(65);
    }

    [Fact]
    public async Task BuildAsync_ReadsEachOfSeveralEditsFromItsOwnStart()
    {
        const long hour = 3_600_000;
        SetupSpans(new ProfileSpan("Rhys", From, To, null));
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>())).ReturnsAsync(
            [Sensitivity(From + 8 * hour, 65), Sensitivity(From + 4 * hour, 50), Sensitivity(From - 24 * hour, 35)]);

        var timeline = await _sut.BuildAsync(From, To);

        new[] { 1, 5, 9 }.Select(h => timeline.SnapshotAt(From + h * hour).FindSensitivityAt(From + h * hour))
            .Should().Equal(35, 50, 65);
    }

    [Fact]
    public async Task ANamedProfileIsReadWithoutTheActivationsAdjustment_TheActiveOneWithIt()
    {
        _therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var adjustment = new CircadianAdjustment(150, 7_200_000);
        _activeProfile.SetupActive(adjustment: adjustment);
        SetupSpans(new ProfileSpan("Default", From, To, adjustment));

        (await _sut.BuildAsync(From, To, "Rhys")).SnapshotAt(Middle).CcpPercentage.Should().BeNull();
        (await _sut.GetSnapshotAtAsync(Middle, "Rhys")).CcpPercentage.Should().BeNull();
        var active = await _sut.GetSnapshotAtAsync(Middle);
        active.CcpPercentage.Should().Be(150);
        active.CcpTimeshiftMs.Should().Be(7_200_000);
    }

    [Fact]
    public async Task BuildAsync_ReadsANamedProfileWithoutAnySwitchInTheWindow_AsThePointResolversDo()
    {
        const long hour = 3_600_000;
        const long start = From + hour;
        const long end = From + 3 * hour;
        var switched = new CircadianAdjustment(150, 0);
        var own = new ProfileActivationSnapshot { Sensitivity = Sensitivity(From, 20).Entries, CarbRatio = CarbRatio(From, 5).Entries };
        SetupSpans(
            new ProfileSpan("Default", From, start, null),
            new ProfileSpan("Default", start, end, switched),
            new ProfileSpan("Rhys", end, To, null, own));
        _activeProfile.SetupActiveAt(t => ActiveProfileResolverMock.Active(adjustment: t is >= start and < end ? switched : null));
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Night", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Sensitivity(Middle, 75), Sensitivity(From - 24 * hour, 60)]);
        _carbRatio.Setup(r => r.GetByProfileNameAsync("Night", It.IsAny<CancellationToken>()))
            .ReturnsAsync([CarbRatio(From - 24 * hour, 12)]);
        var versions = new ProfileVersionCache(TestTenantCache.Create(_cache));
        var sensitivityAt = new SensitivityResolver(
            _sensitivity.Object, _settingsRepo.Object, _patientRecords.Object, _activeProfile.Object, versions,
            Mock.Of<IProfileActivationResolver>(), TimeProvider.System, NullLogger<SensitivityResolver>.Instance);
        var carbRatioAt = new CarbRatioResolver(
            _carbRatio.Object, _settingsRepo.Object, _patientRecords.Object, _activeProfile.Object, versions,
            NullLogger<CarbRatioResolver>.Instance);

        var timeline = await _sut.BuildAsync(From, To, "Night");

        long[] instants = [From, start - 1, start, end - 1, end, Middle - 1, Middle, To - 1];
        var points = new List<(double?, double?)>();
        foreach (var t in instants)
            points.Add((await sensitivityAt.FindSensitivityAsync(t, "Night"), await carbRatioAt.GetCarbRatioAsync(t, "Night")));
        points.Should().Equal((60, 12), (60, 12), (60, 12), (60, 12), (60, 12), (60, 12), (75, 12), (75, 12));
        instants.Select(t => (timeline.SnapshotAt(t).FindSensitivityAt(t), timeline.SnapshotAt(t).CarbRatioAt(t))).Should().Equal(points);
    }

    [Fact]
    public async Task BuildAsync_SplitsWhereANewCarbRatioVersionTakesEffect()
    {
        SetupSpans(new ProfileSpan("Rhys", From, To, null));
        _carbRatio.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            CarbRatio(Middle, 14),
            CarbRatio(From - 86_400_000, 11),
        ]);

        var timeline = await _sut.BuildAsync(From, To);

        timeline.Segments.Select(s => (s.StartMills, s.EndMills)).Should().Equal((From, Middle), (Middle, To));
        timeline.SnapshotAt(From).CarbRatioAt(From).Should().Be(11);
        timeline.SnapshotAt(Middle).CarbRatioAt(Middle).Should().Be(14);
    }

    private static SensitivitySchedule Sensitivity(long fromMills, double value) => new()
    {
        ProfileName = "Rhys",
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(fromMills).UtcDateTime,
        Entries = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = value }],
    };

    /// <summary>
    /// A customized snapshot already has its percentage applied, so the segment reads its schedules
    /// with no CCP: its span carries no <see cref="ProfileSpan.Adjustment"/>.
    /// </summary>
    [Fact]
    public async Task BuildAsync_ReadsAnActivationsOwnSchedulesWithoutScalingThemAgain()
    {
        SetupSpans(new ProfileSpan("Rhys", From, To, null, new ProfileActivationSnapshot
        {
            Sensitivity = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 55 }],
        }));

        var timeline = await _sut.BuildAsync(From, To);

        var snapshot = timeline.SnapshotAt(From);
        snapshot.CcpPercentage.Should().BeNull();
        snapshot.FindSensitivityAt(From).Should().Be(55);
    }

    [Fact]
    public async Task BuildAsync_CutsAnActivationsOwnSchedulesWhereASettingsVersionTakesEffect()
    {
        SetupSpans(new ProfileSpan("Rhys", From, To, null, new ProfileActivationSnapshot
        {
            Sensitivity = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 55 }],
        }));
        _settingsRepo.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new TherapySettings { ProfileName = "Rhys", Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Middle).UtcDateTime, Timezone = "Etc/GMT-3" },
            new TherapySettings { ProfileName = "Rhys", Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From - 86_400_000).UtcDateTime, Timezone = "UTC" },
        ]);

        var timeline = await _sut.BuildAsync(From, To);

        timeline.Segments.Select(s => (s.StartMills, s.EndMills, s.Snapshot.Timezone?.BaseUtcOffset))
            .Should().Equal((From, Middle, TimeSpan.Zero), (Middle, To, TimeSpan.FromHours(3)));
    }

    [Theory]
    [InlineData(null, "Etc/GMT-3", 3)]
    [InlineData("Etc/GMT-5", "Etc/GMT-3", 5)]
    [InlineData(null, null, 1)]
    public async Task BuildAsync_ReadsThePatientsTimezone_ThenTheActivations_ThenItsOwnProfiles(
        string? patient, string? activation, int offsetHours)
    {
        _patientRecords.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord { Timezone = patient });
        _settingsRepo.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>())).ReturnsAsync(
            [new TherapySettings { ProfileName = "Rhys", Timezone = "Etc/GMT-1" }]);
        SetupSpans(new ProfileSpan("Rhys", From, To, null, new ProfileActivationSnapshot { Timezone = activation }));

        (await _sut.BuildAsync(From, To)).SnapshotAt(From).Timezone!.BaseUtcOffset.Should().Be(TimeSpan.FromHours(offsetHours));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task BuildAsync_ReadsAStoredPercentageAtOrBelowZeroAsNoAdjustment(int percentage)
    {
        SetupSpans(new ProfileSpan(
            "Rhys", From, To, CircadianAdjustment.Of(new ProfileActivation { Percentage = percentage })));
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Sensitivity(From - 86_400_000, 40)]);

        var snapshot = (await _sut.BuildAsync(From, To)).SnapshotAt(From);

        snapshot.CcpPercentage.Should().Be(100);
        snapshot.FindSensitivityAt(From).Should().Be(40);
    }

    [Fact]
    public async Task BuildAsync_ReadsTheDiaOfAnActivationsOwnSchedulesAsTheLookupAtItsStartDoes()
    {
        _therapySettings.Setup(t => t.GetDIAAsync(From, null, It.IsAny<CancellationToken>())).ReturnsAsync(7);
        _therapySettings.Setup(t => t.GetDIAAsync(From, "Rhys", It.IsAny<CancellationToken>())).ReturnsAsync(4);
        SetupSpans(new ProfileSpan("Rhys", From, To, null, new ProfileActivationSnapshot
        {
            Basal = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 1.1 }],
        }));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.SnapshotAt(From).Dia.Should().Be(7);
    }

    [Fact]
    public async Task BuildAsync_TakesDiaFromTheResolver_WhenNoTherapySettingsExist()
    {
        _therapySettings.Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4.5);
        SetupSpans(new ProfileSpan("Rhys", From, To, null));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.SnapshotAt(From).Dia.Should().Be(4.5);
    }

    [Fact]
    public async Task BuildAsync_WithNoTherapySettings_HasNoCarbRatioAndNoAbsorptionRate()
    {
        SetupSpans(new ProfileSpan("Rhys", From, To, null));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.SnapshotAt(From).CarbRatioAt(From).Should().BeNull();
        timeline.SnapshotAt(From).CarbsPerHour.Should().BeNull();
    }

    [Fact]
    public async Task BuildAsync_WithNoTherapySettings_UsesTheTenantsOwnAbsorptionRate()
    {
        _therapySettings
            .Setup(t => t.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(25);
        SetupSpans(new ProfileSpan("Rhys", From, To, null));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.SnapshotAt(From).CarbsPerHour.Should().Be(25);
    }

    [Fact]
    public async Task BuildAsync_ReadsAnActivationsOwnAbsorptionRateAndCarbRatio()
    {
        _therapySettings
            .Setup(t => t.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(20);
        SetupSpans(new ProfileSpan("Rhys", From, To, null, new ProfileActivationSnapshot
        {
            CarbsHr = 35,
            CarbRatio = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 9 }],
        }));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.SnapshotAt(From).CarbsPerHour.Should().Be(35);
        timeline.SnapshotAt(From).CarbRatioAt(From).Should().Be(9);
    }

    [Fact]
    public async Task BuildAsync_AnActivationThatSetsNoAbsorptionRate_ReadsTheStoredRate()
    {
        _therapySettings
            .Setup(t => t.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(25);
        SetupSpans(new ProfileSpan("Rhys", From, To, null, new ProfileActivationSnapshot
        {
            CarbsHr = null,
            CarbRatio = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 9 }],
        }));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.SnapshotAt(From).CarbsPerHour.Should().Be(25);
        timeline.SnapshotAt(From).CarbRatioAt(From).Should().Be(9);
    }

    [Fact]
    public async Task BuildAsync_WithCarbRatioAndSensitivitySchedulesAndNoTherapySettings_ReadsBoth()
    {
        _carbRatio.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>()))
            .ReturnsAsync([CarbRatio(From - 86_400_000, 11)]);
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Sensitivity(From - 86_400_000, 40)]);
        SetupSpans(new ProfileSpan("Rhys", From, To, null));

        var timeline = await _sut.BuildAsync(From, To);

        timeline.SnapshotAt(From).CarbRatioAt(From).Should().Be(11);
        timeline.SnapshotAt(From).FindSensitivityAt(From).Should().Be(40);
    }

    [Fact]
    public async Task BuildAsync_WithNoTherapySettings_ReadsTheCarbRatioTheCarbRatioResolverReads()
    {
        _carbRatio.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>()))
            .ReturnsAsync([CarbRatio(From - 86_400_000, 11)]);
        SetupSpans(new ProfileSpan("Rhys", From, To, null));
        var resolver = new CarbRatioResolver(
            _carbRatio.Object,
            Mock.Of<ITherapySettingsRepository>(),
            Mock.Of<IPatientRecordRepository>(),
            _activeProfile.Object,
            new ProfileVersionCache(TestTenantCache.Create(_cache)),
            NullLogger<CarbRatioResolver>.Instance);
        _activeProfile.SetupActive("Rhys");

        var timeline = await _sut.BuildAsync(From, To);

        var live = await resolver.GetCarbRatioAsync(From);
        live.Should().Be(11);
        timeline.SnapshotAt(From).CarbRatioAt(From).Should().Be(live);
    }

    private static CarbRatioSchedule CarbRatio(long fromMills, double value) => new()
    {
        ProfileName = "Rhys",
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(fromMills).UtcDateTime,
        Entries = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = value }],
    };
}
