using Nocturne.API.Services.ChartData;

namespace Nocturne.API.Tests.Services.ChartData;

public class BasalAxisTests
{
    private static BasalPoint Point(double rate, double? scheduled = null) => new() { Rate = rate, ScheduledRate = scheduled };

    [Fact]
    public void IsTheHighestDeliveredRate() =>
        BasalAxis.MaxRate([Point(0.5), Point(1.3), Point(0.9)]).Should().Be(1.3);

    [Fact]
    public void WhenTheScheduleReachesHigherThanEveryDeliveredRate_IsTheSchedulesPeak() =>
        BasalAxis.MaxRate([Point(0.5, 0.8), Point(0.4, 2.1)]).Should().Be(2.1);

    [Fact]
    public void IsNotRaisedToAFloorOrScaledUp() =>
        BasalAxis.MaxRate([Point(0.3, 0.4)]).Should().Be(0.4);

    [Fact]
    public void OfAnEmptyWindow_IsZero() =>
        BasalAxis.MaxRate([]).Should().Be(0);
}
