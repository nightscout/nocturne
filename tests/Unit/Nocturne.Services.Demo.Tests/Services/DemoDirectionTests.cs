using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Services.Demo.Services;
using Xunit;

namespace Nocturne.Services.Demo.Tests.Services;

public class DemoDirectionTests
{
    [Theory]
    [InlineData(15.01, Direction.DoubleUp)]
    [InlineData(15.0, Direction.SingleUp)]
    [InlineData(10.01, Direction.SingleUp)]
    [InlineData(10.0, Direction.FortyFiveUp)]
    [InlineData(5.01, Direction.FortyFiveUp)]
    [InlineData(5.0, Direction.Flat)]
    [InlineData(0.0, Direction.Flat)]
    [InlineData(-5.0, Direction.Flat)]
    [InlineData(-5.01, Direction.FortyFiveDown)]
    [InlineData(-10.0, Direction.FortyFiveDown)]
    [InlineData(-10.01, Direction.SingleDown)]
    [InlineData(-15.0, Direction.SingleDown)]
    [InlineData(-15.01, Direction.DoubleDown)]
    public void A_five_minute_change_gets_the_arrow_of_its_rate_per_minute(double change, Direction expected)
    {
        DemoDataGenerator.CalculateDirection(change).Should().Be(expected);
    }
}
