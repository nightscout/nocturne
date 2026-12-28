using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

public class RelativeTempBasalRateTests
{
    [Theory]
    [InlineData(0, 0.8)]
    [InlineData(-50, 0.4)]
    [InlineData(50, 1.2)]
    [InlineData(-100, 0)]
    [InlineData(-150, 0)]
    public void APercent_IsAChangeFromTheScheduledRate_AndNeverDeliversLessThanNothing(double percent, double rate) =>
        Assert.Equal(rate, TempBasal.RateRelativeTo(0.8, percent), 9);
}
