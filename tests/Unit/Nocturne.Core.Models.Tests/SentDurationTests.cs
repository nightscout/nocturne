using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class SentDurationTests
{
    private const long Start = 1704067200000;
    private const double AapsNoEnd = 153722867280912;

    private static readonly long LastMills = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    [Fact]
    public void EndOf_AddsTheMinutes() =>
        SentDuration.EndOf(Start, 4.5).Should().Be((Start + 270_000).ToUtcDateTime());

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void EndOf_WithNoLength_IsTheStart(double minutes) =>
        SentDuration.EndOf(Start, minutes).Should().Be(Start.ToUtcDateTime());

    [Fact]
    public void EndOf_IsNullOnlyPastTheLastDate()
    {
        SentDuration.EndOf(LastMills - 60_000, 1).Should().Be(LastMills.ToUtcDateTime());
        SentDuration.EndOf(LastMills - 59_999, 1).Should().BeNull();
        SentDuration.EndOf(Start, AapsNoEnd).Should().BeNull();
        SentDuration.EndOf(Start, double.MaxValue).Should().BeNull();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0d, false)]
    [InlineData(30d, true)]
    [InlineData(AapsNoEnd, false)]
    public void Ends_IsForALengthThatEndsAtADate(double? minutes, bool ends) =>
        SentDuration.Ends(new Treatment { Mills = Start, Duration = minutes }).Should().Be(ends);
}
