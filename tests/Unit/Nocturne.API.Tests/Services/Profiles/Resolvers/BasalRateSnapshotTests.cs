using FluentAssertions;
using Moq;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>The schedules and the timezone a profile switch was uploaded with, at the basal lookups.</summary>
public class BasalRateSnapshotTests : BasalRateResolverTestBase
{
    private static readonly ProfileActivationSnapshot Switch = new()
    {
        Basal = [new ScheduleEntry { TimeAsSeconds = 0, Value = 3 }, new ScheduleEntry { TimeAsSeconds = 6 * 3600, Value = 4 }],
        Timezone = "America/New_York",
    };

    [Fact]
    public async Task AProfileAskedForByName_IsReadFromTheStore_NotFromTheSwitchInForce()
    {
        _activeProfileResolver.Setup(r => r.GetActiveSchedulesAsync(NoonMills, It.IsAny<CancellationToken>())).ReturnsAsync(Switch);
        _repo.Setup(r => r.GetByProfileNameAsync("Weekend", It.IsAny<CancellationToken>())).ReturnsAsync([MakeSchedule((0, 0.7))]);

        (await _sut.GetBasalRateAsync(NoonMills)).Should().Be(4);
        (await _sut.GetBasalRateAsync(NoonMills, "Weekend")).Should().Be(0.7);
    }

    [Fact]
    public async Task ALookupOverARange_ReadsTheSwitchsScheduleInTheSwitchsTimezone()
    {
        const long hour = 3_600_000;
        _activeProfileResolver
            .Setup(r => r.GetProfileSpansForRangeAsync(NoonMills - 2 * hour, NoonMills, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", NoonMills - 2 * hour, null, null, Switch)]);

        var rateAt = await _sut.BuildResolverAsync(NoonMills - 2 * hour, NoonMills);

        // 06:00 in New York is 11:00 UTC.
        rateAt(NoonMills - hour - 1).Should().Be(3);
        rateAt(NoonMills - hour).Should().Be(4);
    }
}
