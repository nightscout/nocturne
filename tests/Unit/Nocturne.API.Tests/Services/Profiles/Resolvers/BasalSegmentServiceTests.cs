using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>The schedule versions <see cref="BasalSegmentService"/> reads across a window.</summary>
public sealed class BasalSegmentServiceTests : IDisposable
{
    private const long Hour = 3_600_000;
    private const long HalfMinute = 30_000;
    private const long From = 1_705_320_000_000;
    private const long To = From + 4 * Hour;

    private readonly Mock<IActiveProfileResolver> _activeProfile = ActiveProfileResolverMock.WithDefault();
    private readonly Mock<IBasalScheduleRepository> _schedules = new();
    private readonly Mock<ITherapySettingsRepository> _settings = new();
    private readonly Mock<IPatientRecordRepository> _patient = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public BasalSegmentServiceTests() =>
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", From, To, null)]);

    public void Dispose() => _cache.Dispose();

    private static BasalSchedule Version(long fromMills, double rate, string profile = "Default") => new()
    {
        ProfileName = profile,
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(fromMills).UtcDateTime,
        Entries = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = rate }],
    };

    private BasalSegmentService Service() => new(
        _activeProfile.Object,
        _schedules.Object,
        _settings.Object,
        _patient.Object,
        new ProfileVersionCache(TestTenantCache.Create(_cache)));

    private async Task<IReadOnlyList<BasalSegment>> SegmentsAsync() =>
        await Service().GetSegmentsAsync(From, To).ToListAsync();

    [Fact]
    public async Task WithNoScheduleVersion_ThereIsNoSegment()
    {
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        (await SegmentsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task WithNoActiveProfile_ThereIsNoSegment()
    {
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        (await SegmentsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AProfileWithNoSchedule_LeavesItsSpanUncovered()
    {
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", From, From + Hour, null), new ProfileSpan("Empty", From + Hour, To, null)]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From, 0.7)]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Empty", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        (await SegmentsAsync()).Should().NotBeEmpty()
            .And.OnlyContain(s => s.UnitsPerHour == 0.7 && s.EndMills <= From + Hour);
    }

    [Fact]
    public async Task BeforeTheFirstScheduleVersion_TheNewestIsRead()
    {
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From + 2 * Hour, 1.2), Version(From + Hour, 0.8)]);

        var segments = await SegmentsAsync();

        segments.Where(s => s.StartMills < From + Hour)
            .Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 1.2);
        segments.Where(s => s.StartMills >= From + Hour && s.StartMills < From + 2 * Hour)
            .Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 0.8);
        segments.Where(s => s.StartMills >= From + 2 * Hour)
            .Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 1.2);
    }

    [Fact]
    public async Task ANamedProfile_IsReadOverTheWholeWindow_UnderTheAdjustmentInForceAtEachInstant()
    {
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProfileSpan("Default", From, From + Hour, new CircadianAdjustment(50, 0)),
                new ProfileSpan("Default", From + Hour, To, new CircadianAdjustment(200, 0)),
            ]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From, 0.7)]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Night", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From, 0.8, "Night")]);

        var segments = await Service().GetSegmentsAsync(From, To, "Night").ToListAsync();

        segments.Should().OnlyContain(s => s.ProfileName == "Night");
        segments.Where(s => s.StartMills < From + Hour)
            .Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 0.4 && s.EndMills <= From + Hour);
        segments.Where(s => s.StartMills >= From + Hour)
            .Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 1.6);
        segments[0].StartMills.Should().Be(From);
        segments[^1].EndMills.Should().Be(To);
    }

    [Fact]
    public async Task ANamedProfile_IsReadFromTheStore_NotFromTheActivationsOwnSchedules()
    {
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", From, To, null,
                new ProfileActivationSnapshot { Basal = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 2.0 }] })]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Night", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From, 0.8, "Night")]);

        var segments = await Service().GetSegmentsAsync(From, To, "Night").ToListAsync();

        segments.Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 0.8);
    }

    [Fact]
    public async Task AnActivationsOwnBasal_IsReadInPlaceOfTheStoredVersions()
    {
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", From, To, null,
                new ProfileActivationSnapshot { Basal = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 2.0 }] })]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From - Hour, 0.7)]);

        (await SegmentsAsync()).Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 2.0);
    }

    [Fact]
    public async Task AnActivationWithNoBasalOfItsOwn_HasNoSegment()
    {
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", From, To, null,
                new ProfileActivationSnapshot { Sensitivity = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 50 }] })]);

        (await SegmentsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ANamedProfileRead_DoesNotAnswerFromTheActiveProfilesCachedWindow()
    {
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From, 0.7)]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Night", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From, 0.4, "Night")]);
        var service = Service();

        var active = await service.GetSegmentsAsync(From, To).ToListAsync();
        var named = await service.GetSegmentsAsync(From, To, "Night").ToListAsync();

        active.Should().OnlyContain(s => s.UnitsPerHour == 0.7);
        named.Should().OnlyContain(s => s.UnitsPerHour == 0.4);
    }

    private static TherapySettings Settings(long fromMills, string timezone) => new()
    {
        ProfileName = "Default",
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(fromMills).UtcDateTime,
        Timezone = timezone,
    };

    /// <summary>A schedule of 1.0 from midnight and 2.0 from 02:00, local time.</summary>
    private static BasalSchedule TwoRateVersion() => new()
    {
        ProfileName = "Default",
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From - 24 * Hour).UtcDateTime,
        Entries =
        [
            new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 1.0 },
            new ScheduleEntry { Time = "02:00", TimeAsSeconds = 7_200, Value = 2.0 },
        ],
    };

    private static readonly long Midnight = DateTimeOffset.Parse("2024-01-15T00:00:00Z").ToUnixTimeMilliseconds();

    private async Task<IReadOnlyList<BasalSegment>> DaySegmentsAsync(ProfileActivationSnapshot? snapshot = null)
    {
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(Midnight, Midnight + 6 * Hour, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", Midnight, Midnight + 6 * Hour, null, snapshot)]);
        return await Service().GetSegmentsAsync(Midnight, Midnight + 6 * Hour).ToListAsync();
    }

    [Fact]
    public async Task ASettingsTimezoneChangeInsideOneScheduleVersion_MovesTheScheduleAtTheChange()
    {
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([TwoRateVersion()]);
        _settings.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Settings(Midnight + Hour, "Etc/GMT-3"), Settings(Midnight - 24 * Hour, "UTC")]);

        var segments = await DaySegmentsAsync();

        // From 01:00 UTC the local time is UTC+3, so 02:00 local was 23:00 UTC the night before.
        segments.Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour)).Should().Equal(
            (Midnight, Midnight + Hour, 1.0),
            (Midnight + Hour, Midnight + 6 * Hour, 2.0));
    }

    [Fact]
    public async Task ASettingsTimezoneChange_MovesAnActivationsOwnScheduleAtTheChange()
    {
        _settings.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Settings(Midnight + Hour, "Etc/GMT-3"), Settings(Midnight - 24 * Hour, "UTC")]);

        var segments = await DaySegmentsAsync(new ProfileActivationSnapshot { Basal = TwoRateVersion().Entries });

        segments.Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour)).Should().Equal(
            (Midnight, Midnight + Hour, 1.0),
            (Midnight + Hour, Midnight + 6 * Hour, 2.0));
    }

    [Fact]
    public async Task ASettingsVersionInTheSameTimezone_DoesNotCutTheSchedule()
    {
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([TwoRateVersion()]);
        _settings.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Settings(Midnight + Hour, "UTC"), Settings(Midnight - 24 * Hour, "UTC")]);

        var segments = await DaySegmentsAsync();

        segments.Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour)).Should().Equal(
            (Midnight, Midnight + 2 * Hour - HalfMinute, 1.0),
            (Midnight + 2 * Hour - HalfMinute, Midnight + 6 * Hour, 2.0));
    }

    [Fact]
    public async Task ThePatientsTimezone_OutranksASettingsTimezoneChange()
    {
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([TwoRateVersion()]);
        _settings.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Settings(Midnight + Hour, "Etc/GMT-3"), Settings(Midnight - 24 * Hour, "UTC")]);
        _patient.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "UTC" });

        var segments = await DaySegmentsAsync();

        segments.Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour)).Should().Equal(
            (Midnight, Midnight + 2 * Hour - HalfMinute, 1.0),
            (Midnight + 2 * Hour - HalfMinute, Midnight + 6 * Hour, 2.0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task AStoredPercentageAtOrBelowZero_LeavesTheRateUnadjusted(int percentage)
    {
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan(
                "Default", From, To, CircadianAdjustment.Of(new ProfileActivation { Percentage = percentage }))]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(From, 0.7)]);

        (await SegmentsAsync()).Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 0.7);
    }
}
