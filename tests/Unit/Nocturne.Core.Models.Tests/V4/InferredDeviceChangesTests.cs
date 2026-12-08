using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class InferredDeviceChangesTests
{
    private const long InferredMills = 1_700_000_000_000;

    private static long Minutes(int minutesAfterTheInference) => InferredMills + minutesAfterTheInference * 60_000L;

    [Fact]
    public void Reach_IsTheWidestSpanBetweenTheReadings_AndTheSlack()
    {
        InferredDeviceChanges.Reach.Should().Be(TimeSpan.FromHours(3));
    }

    [Theory]
    [InlineData(DeviceEventType.ReservoirChange, DeviceEventType.ReservoirChange, true)]
    [InlineData(DeviceEventType.ReservoirChange, DeviceEventType.InsulinChange, true)]
    [InlineData(DeviceEventType.ReservoirChange, DeviceEventType.PumpBatteryChange, false)]
    [InlineData(DeviceEventType.ReservoirChange, DeviceEventType.SiteChange, false)]
    [InlineData(DeviceEventType.PumpBatteryChange, DeviceEventType.PumpBatteryChange, true)]
    [InlineData(DeviceEventType.PumpBatteryChange, DeviceEventType.ReservoirChange, false)]
    [InlineData(DeviceEventType.SensorStart, DeviceEventType.SensorStart, false)]
    public void IsSameChange_MatchesTheKindsARiseCanStandFor(DeviceEventType inferred, DeviceEventType recorded, bool same)
    {
        InferredDeviceChanges.IsSameChange(inferred, recorded).Should().Be(same);
    }

    /// <summary>Readings 40 minutes apart: the span runs from 120 minutes before the inference to 160 after.</summary>
    [Theory]
    [InlineData(-120, true)]
    [InlineData(-121, false)]
    [InlineData(20, true)]
    [InlineData(160, true)]
    [InlineData(161, false)]
    public void IsWithinSpan_ReachesTheSlackBeyondBothReadings(int minutesAfter, bool within)
    {
        InferredDeviceChanges.IsWithinSpan(InferredMills, Minutes(40), Minutes(minutesAfter)).Should().Be(within);
    }

    [Theory]
    [InlineData(-120, true)]
    [InlineData(120, true)]
    [InlineData(121, false)]
    public void IsWithinSpan_WithoutTheRisingReading_SpansTheInferredTimeAlone(int minutesAfter, bool within)
    {
        InferredDeviceChanges.IsWithinSpan(InferredMills, null, Minutes(minutesAfter)).Should().Be(within);
    }

    [Theory]
    [InlineData(300, 180, true)]
    [InlineData(300, 181, false)]
    [InlineData(-30, 120, true)]
    [InlineData(-30, 121, false)]
    public void IsWithinSpan_KeepsTheRisingReadingWithinTheLongestGapAfterTheInference(
        int risingReadingAfter, int minutesAfter, bool within)
    {
        InferredDeviceChanges.IsWithinSpan(InferredMills, Minutes(risingReadingAfter), Minutes(minutesAfter))
            .Should().Be(within);
    }
}
