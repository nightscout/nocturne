using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Moq;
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
    private const long From = 1_705_320_000_000;
    private const long To = From + 4 * Hour;

    private readonly Mock<IActiveProfileResolver> _activeProfile = ActiveProfileResolverMock.WithDefault();
    private readonly Mock<IBasalScheduleRepository> _schedules = new();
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
        Mock.Of<ITherapySettingsRepository>(),
        Mock.Of<IPatientRecordRepository>(),
        TestTenantCache.Create(_cache));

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
}
