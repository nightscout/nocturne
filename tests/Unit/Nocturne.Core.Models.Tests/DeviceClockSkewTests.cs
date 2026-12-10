using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class DeviceClockSkewTests
{
    [Fact]
    public void The_latest_credible_time_is_five_minutes_after_now()
    {
        var now = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);

        DeviceClockSkew.LatestCredible(now).Should().Be(now.AddMinutes(5));
        DeviceClockSkew.Tolerance.Should().Be(TimeSpan.FromMilliseconds(DeviceClockSkew.ToleranceMs));
    }
}
