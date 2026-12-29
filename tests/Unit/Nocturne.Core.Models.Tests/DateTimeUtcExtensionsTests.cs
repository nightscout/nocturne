using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class DateTimeUtcExtensionsTests
{
    private const long Instant = 1_790_000_000_000;

    private static readonly DateTime UtcValue = DateTimeOffset.FromUnixTimeMilliseconds(Instant).UtcDateTime;

    [Fact]
    public void ToMills_ReadsUnspecifiedAsUtc()
    {
        DateTime.SpecifyKind(UtcValue, DateTimeKind.Unspecified).ToMills().Should().Be(Instant);
    }

    [Fact]
    public void ToMills_KeepsUtcInstant()
    {
        UtcValue.ToMills().Should().Be(Instant);
    }

    [Fact]
    public void ToMills_ConvertsLocalToTheSameInstant()
    {
        UtcValue.ToLocalTime().ToMills().Should().Be(Instant);
    }

    [Fact]
    public void ToUtcDateTime_RoundTripsWithToMills()
    {
        Instant.ToUtcDateTime().ToMills().Should().Be(Instant);
    }

    [Fact]
    public void ToUtcDateTime_IsUtcKind()
    {
        Instant.ToUtcDateTime().Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void ToUtcDateTime_ReadsZeroAsTheEpoch()
    {
        0L.ToUtcDateTime().Should().Be(DateTime.UnixEpoch);
    }

    [Fact]
    public void ToUtcDateTime_ReadsNegativeBeforeTheEpoch()
    {
        (-1L).ToUtcDateTime().Should().Be(DateTime.UnixEpoch.AddMilliseconds(-1));
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public void ToUtcDateTime_ThrowsOutsideTheRepresentableRange(long mills)
    {
        var act = () => mills.ToUtcDateTime();

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    public void AddHoursOrNull_IsNullPastTheDatesThereAre(double hours) =>
        DateTime.UnixEpoch.AddHoursOrNull(hours).Should().BeNull();

    [Fact]
    public void AddHoursOrNull_AddsAsAddHoursDoes()
    {
        var start = new DateTime(2026, 11, 21, 8, 0, 0, DateTimeKind.Utc);

        start.AddHoursOrNull(-72.5).Should().Be(start.AddHours(-72.5)).And.BeIn(DateTimeKind.Utc);
        DateTime.MaxValue.AddHoursOrNull(0).Should().BeNull("a zone could still move it past the last date");
        DateTime.MaxValue.AddHoursOrNull(-24).Should().NotBeNull();
        DateTime.MinValue.AddHoursOrNull(-1).Should().BeNull();
    }
}
