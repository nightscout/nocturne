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

    private static BasalPoint Momentary(double rate, double? scheduled = null)
    {
        var point = Point(rate, scheduled);
        point.IsMomentary = true;
        return point;
    }

    [Fact]
    public void LeavesOutAMomentaryRate_AndKeepsTheScheduleUnderIt()
    {
        BasalAxis.MaxRate([Point(0.9), Momentary(1080), Point(1.3)]).Should().Be(1.3);
        BasalAxis.MaxRate([Point(0.9), Momentary(1080, 1.6)]).Should().Be(1.6);
    }

    [Fact]
    public void OfAMomentaryRateBesideNoneAboveZero_IsThatRate() =>
        BasalAxis.MaxRate([Point(0), Momentary(1080)]).Should().Be(1080);

    [Fact]
    public void CutsAMomentaryRateAboveTheHighestHeldOne()
    {
        BasalAxis.CutAbove([(0.9, false), (1080, true), (null, false), (1.3, false)]).Should().Be(1.3);
        BasalAxis.CutAbove([(0.9, false), (1.1, true), (1.3, false)]).Should().BeNull("the momentary rate fits");
        BasalAxis.CutAbove([(0.9, false), (1.3, false)]).Should().BeNull();
        BasalAxis.CutAbove([(0, false), (1080, true)]).Should().BeNull("no other rate is above zero");
        BasalAxis.CutAbove([(null, false)]).Should().BeNull();
        BasalAxis.CutAbove([]).Should().BeNull();
    }

    [Fact]
    public void ReachesTheRateDrawnForAnExtendedBolusThatABolusCounts()
    {
        BasalPoint[] series = [new() { Rate = 1, ScheduledRate = 1, Drawn = new() { Rate = 2.5 } }, Point(1.3)];

        BasalAxis.MaxRate(series).Should().Be(2.5);
        BasalAxis.HighestDelivered(series).Should().Be(1.3, "a report states the basal without the bolus");
    }

    [Fact]
    public void OfAnEmptyWindow_IsZero() =>
        BasalAxis.MaxRate([]).Should().Be(0);
}
