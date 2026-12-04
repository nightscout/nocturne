using Nocturne.API.Services.ChartData;

namespace Nocturne.API.Tests.Services.ChartData;

public class BasalAxisTests
{
    private static BasalPoint[] Rates(params double[] rates) => [.. rates.Select(rate => new BasalPoint { Rate = rate })];

    [Fact]
    public void IsTwoAndAHalfTimesTheScheduledRate() =>
        BasalAxis.MaxRate(0.8, Rates(0.5)).Should().Be(2.0);

    [Fact]
    public void WithNoSchedule_IsTheUnscheduledLimit() =>
        BasalAxis.MaxRate(null, []).Should().Be(2.5);

    [Fact]
    public void IsNeverBelowTheHighestRateDrawn() =>
        BasalAxis.MaxRate(0.8, Rates(0.5, 3.4)).Should().Be(3.4);
}
