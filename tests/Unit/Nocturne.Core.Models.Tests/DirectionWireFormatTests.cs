using FluentAssertions;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class DirectionWireFormatTests
{
    [Theory]
    [InlineData(Direction.NONE, "NONE")]
    [InlineData(Direction.TripleUp, "TripleUp")]
    [InlineData(Direction.DoubleUp, "DoubleUp")]
    [InlineData(Direction.SingleUp, "SingleUp")]
    [InlineData(Direction.FortyFiveUp, "FortyFiveUp")]
    [InlineData(Direction.Flat, "Flat")]
    [InlineData(Direction.FortyFiveDown, "FortyFiveDown")]
    [InlineData(Direction.SingleDown, "SingleDown")]
    [InlineData(Direction.DoubleDown, "DoubleDown")]
    [InlineData(Direction.TripleDown, "TripleDown")]
    [InlineData(Direction.NotComputable, "NOT COMPUTABLE")]
    [InlineData(Direction.RateOutOfRange, "RATE OUT OF RANGE")]
    [InlineData(Direction.CgmError, "CGM ERROR")]
    public void ToWireString_UsesLegacyNightscoutSpelling(Direction direction, string expected)
    {
        direction.ToWireString().Should().Be(expected);
    }

    [Fact]
    public void Parse_RoundTripsEveryWireString()
    {
        foreach (var direction in Enum.GetValues<Direction>())
        {
            DirectionExtensions.Parse(direction.ToWireString()).Should().Be(direction);
        }
    }

    [Theory]
    [InlineData("NOT COMPUTABLE", Direction.NotComputable)]
    [InlineData("NotComputable", Direction.NotComputable)]
    [InlineData("not computable", Direction.NotComputable)]
    [InlineData("notcomputable", Direction.NotComputable)]
    [InlineData("RATE OUT OF RANGE", Direction.RateOutOfRange)]
    [InlineData("RateOutOfRange", Direction.RateOutOfRange)]
    [InlineData("CGM ERROR", Direction.CgmError)]
    [InlineData("CgmError", Direction.CgmError)]
    [InlineData("NONE", Direction.NONE)]
    [InlineData("None", Direction.NONE)]
    [InlineData("Flat", Direction.Flat)]
    [InlineData("flat", Direction.Flat)]
    [InlineData("FORTYFIVEUP", Direction.FortyFiveUp)]
    public void Parse_AcceptsBothSpellings(string value, Direction expected)
    {
        DirectionExtensions.Parse(value).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("sideways")]
    [InlineData("NOTCOMPUTABLE!")]
    public void TryParse_RejectsUnknownValues(string? value)
    {
        DirectionExtensions.TryParse(value, out var direction).Should().BeFalse();
        direction.Should().Be(Direction.NONE);
        DirectionExtensions.Parse(value).Should().Be(Direction.NONE);
    }

    [Theory]
    [InlineData(1, Direction.DoubleUp)]
    [InlineData(2, Direction.SingleUp)]
    [InlineData(3, Direction.FortyFiveUp)]
    [InlineData(4, Direction.Flat)]
    [InlineData(5, Direction.FortyFiveDown)]
    [InlineData(6, Direction.SingleDown)]
    [InlineData(7, Direction.DoubleDown)]
    [InlineData(8, Direction.NotComputable)]
    [InlineData(9, Direction.RateOutOfRange)]
    public void TryFromTrendNumber_MapsEachNumberOnTheScale(int trend, Direction expected)
    {
        DirectionExtensions.TryFromTrendNumber(trend, out var direction).Should().BeTrue();
        direction.Should().Be(expected);
        direction.ToTrendNumber().Should().Be(trend);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(-1)]
    public void TryFromTrendNumber_RejectsNumbersWithNoDirection(int trend)
    {
        DirectionExtensions.TryFromTrendNumber(trend, out var direction).Should().BeFalse();
        direction.Should().Be(Direction.NONE);
    }

    [Theory]
    [InlineData(GlucoseDirection.None, Direction.NONE)]
    [InlineData(GlucoseDirection.DoubleUp, Direction.DoubleUp)]
    [InlineData(GlucoseDirection.SingleUp, Direction.SingleUp)]
    [InlineData(GlucoseDirection.FortyFiveUp, Direction.FortyFiveUp)]
    [InlineData(GlucoseDirection.Flat, Direction.Flat)]
    [InlineData(GlucoseDirection.FortyFiveDown, Direction.FortyFiveDown)]
    [InlineData(GlucoseDirection.SingleDown, Direction.SingleDown)]
    [InlineData(GlucoseDirection.DoubleDown, Direction.DoubleDown)]
    [InlineData(GlucoseDirection.NotComputable, Direction.NotComputable)]
    [InlineData(GlucoseDirection.RateOutOfRange, Direction.RateOutOfRange)]
    [InlineData(GlucoseDirection.TripleUp, Direction.TripleUp)]
    [InlineData(GlucoseDirection.TripleDown, Direction.TripleDown)]
    [InlineData(GlucoseDirection.CgmError, Direction.CgmError)]
    public void ToDirection_MapsEveryV4Value(GlucoseDirection direction, Direction expected)
    {
        direction.ToDirection().Should().Be(expected);
    }

    [Fact]
    public void EveryLegacyDirection_HasAV4ValueThatMapsBackToIt()
    {
        foreach (var direction in Enum.GetValues<Direction>())
            direction.ToGlucoseDirection()!.Value.ToDirection().Should().Be(direction);
    }

    [Fact]
    public void SensorGlucoseProjection_RoundTripsEveryDirection()
    {
        foreach (var direction in Enum.GetValues<GlucoseDirection>())
        {
            var entry = EntryProjection.FromSensorGlucose(
                new SensorGlucose { Mgdl = 120, Direction = direction }
            );

            entry.Direction.Should().Be(direction.ToWireString());
            entry.DirectionEnum.ToGlucoseDirection().Should().Be(direction);
        }
    }

    [Fact]
    public void SensorGlucoseProjection_EmitsLegacySpellingForSpaceSeparatedValues()
    {
        var entry = EntryProjection.FromSensorGlucose(
            new SensorGlucose { Mgdl = 120, Direction = GlucoseDirection.NotComputable }
        );

        entry.Direction.Should().Be("NOT COMPUTABLE");
        entry.DirectionEnum.Should().Be(Direction.NotComputable);
    }
}

public class DirectionFromRateTests
{
    [Theory]
    [InlineData("3.01", Direction.DoubleUp)]
    [InlineData("3", Direction.SingleUp)]
    [InlineData("2.01", Direction.SingleUp)]
    [InlineData("2", Direction.FortyFiveUp)]
    [InlineData("1.01", Direction.FortyFiveUp)]
    [InlineData("1", Direction.Flat)]
    [InlineData("0", Direction.Flat)]
    [InlineData("-1", Direction.Flat)]
    [InlineData("-1.01", Direction.FortyFiveDown)]
    [InlineData("-2", Direction.FortyFiveDown)]
    [InlineData("-2.01", Direction.SingleDown)]
    [InlineData("-3", Direction.SingleDown)]
    [InlineData("-3.01", Direction.DoubleDown)]
    public void TheArrowEdgesAreStrictAndTheSameEitherWay(string rate, Direction expected)
    {
        DirectionExtensions.FromRate(decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture)).Should().Be(expected);
    }
}
