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

    [Fact]
    public void EndOf_ATreatment_CountsItsMillisecondsFirst()
    {
        SentDuration.EndOf(new Treatment { Mills = Start, Duration = 20, DurationInMilliseconds = 1_204_300 })
            .Should().Be((Start + 1_204_300).ToUtcDateTime());
        SentDuration.EndOf(new Treatment { Mills = Start, Duration = 20, DurationInMilliseconds = 9007199254740991 })
            .Should().BeNull();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0d, false)]
    [InlineData(30d, true)]
    [InlineData(AapsNoEnd, false)]
    public void Ends_IsForALengthThatEndsAtADate(double? minutes, bool ends) =>
        SentDuration.Ends(new Treatment { Mills = Start, Duration = minutes }).Should().Be(ends);

    [Theory]
    [InlineData(1_204_300, 20, false)]
    [InlineData(1_200_000, 45, true)]
    [InlineData(9007199254740991, AapsNoEnd, false)]
    [InlineData(9007199254740991, 20, true)]
    [InlineData(1_200_000, AapsNoEnd, true)]
    public void Disagree_IsForLengthsAMinuteApart_ButNotForTwoWithNoEnd(long exact, double minutes, bool expected) =>
        UploadedLength.Disagree(exact, minutes).Should().Be(expected);
}
