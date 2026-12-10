using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class TimeBoundsTests
{
    private static readonly DateTime Early = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Late = Early.AddDays(5);

    private static readonly DateTime? NoBound = null;

    [Fact]
    public void Later_OfTwoNullBounds_IsNull()
    {
        TimeBounds.Later(NoBound, NoBound).Should().BeNull();
    }

    [Fact]
    public void Earlier_OfTwoNullBounds_IsNull()
    {
        TimeBounds.Earlier(NoBound, NoBound).Should().BeNull();
    }

    [Fact]
    public void Later_WithOneNullBound_IsTheOtherWhicheverSide()
    {
        TimeBounds.Later(Early, NoBound).Should().Be(Early);
        TimeBounds.Later(NoBound, Early).Should().Be(Early);
        TimeBounds.Later((DateTime?)Late, NoBound).Should().Be(Late);
        TimeBounds.Later(NoBound, (DateTime?)Late).Should().Be(Late);
    }

    [Fact]
    public void Earlier_WithOneNullBound_IsTheOtherWhicheverSide()
    {
        TimeBounds.Earlier(Late, NoBound).Should().Be(Late);
        TimeBounds.Earlier(NoBound, Late).Should().Be(Late);
        TimeBounds.Earlier((DateTime?)Early, NoBound).Should().Be(Early);
        TimeBounds.Earlier(NoBound, (DateTime?)Early).Should().Be(Early);
    }

    [Fact]
    public void Later_OfTwoValues_IsTheLaterWhicheverSide()
    {
        TimeBounds.Later(Early, Late).Should().Be(Late);
        TimeBounds.Later(Late, Early).Should().Be(Late);
        TimeBounds.Later((DateTime?)Early, (DateTime?)Late).Should().Be(Late);
        TimeBounds.Later((DateTime?)Late, (DateTime?)Early).Should().Be(Late);
    }

    [Fact]
    public void Earlier_OfTwoValues_IsTheEarlierWhicheverSide()
    {
        TimeBounds.Earlier(Early, Late).Should().Be(Early);
        TimeBounds.Earlier(Late, Early).Should().Be(Early);
        TimeBounds.Earlier((DateTime?)Early, (DateTime?)Late).Should().Be(Early);
        TimeBounds.Earlier((DateTime?)Late, (DateTime?)Early).Should().Be(Early);
    }

    [Fact]
    public void Later_AndEarlier_OfEqualValues_AreThatValue()
    {
        TimeBounds.Later(Early, Early).Should().Be(Early);
        TimeBounds.Earlier(Early, Early).Should().Be(Early);
        TimeBounds.Later((DateTime?)Early, (DateTime?)Early).Should().Be(Early);
        TimeBounds.Earlier((DateTime?)Early, (DateTime?)Early).Should().Be(Early);
    }

    [Fact]
    public void Later_OfAValueAndAFloor_IsTheValueWhenThereIsNoFloor()
    {
        TimeBounds.Later(Early, NoBound).Should().Be(Early);
        TimeBounds.Later(Early, (DateTime?)Late).Should().Be(Late);
        TimeBounds.Later(Late, (DateTime?)Early).Should().Be(Late);
        TimeBounds.Later(Early, (DateTime?)Early).Should().Be(Early);
    }

    [Fact]
    public void Earlier_OfAValueAndACeiling_IsTheValueWhenThereIsNoCeiling()
    {
        TimeBounds.Earlier(Late, NoBound).Should().Be(Late);
        TimeBounds.Earlier(Late, (DateTime?)Early).Should().Be(Early);
        TimeBounds.Earlier(Early, (DateTime?)Late).Should().Be(Early);
        TimeBounds.Earlier(Early, (DateTime?)Early).Should().Be(Early);
    }

    private static readonly DateTimeOffset EarlyOffset = new(2026, 3, 1, 0, 0, 0, TimeSpan.FromHours(10));
    private static readonly DateTimeOffset LateOffset = EarlyOffset.AddDays(5);

    private static readonly DateTimeOffset? NoOffsetBound = null;

    [Fact]
    public void OffsetLater_AndEarlier_OfTwoNullBounds_AreNull()
    {
        TimeBounds.Later(NoOffsetBound, NoOffsetBound).Should().BeNull();
        TimeBounds.Earlier(NoOffsetBound, NoOffsetBound).Should().BeNull();
    }

    [Fact]
    public void OffsetLater_WithOneNullBound_IsTheOtherWhicheverSide()
    {
        TimeBounds.Later(EarlyOffset, NoOffsetBound).Should().Be(EarlyOffset);
        TimeBounds.Later(NoOffsetBound, (DateTimeOffset?)EarlyOffset).Should().Be(EarlyOffset);
        TimeBounds.Later((DateTimeOffset?)LateOffset, NoOffsetBound).Should().Be(LateOffset);
        TimeBounds.Later(NoOffsetBound, (DateTimeOffset?)LateOffset).Should().Be(LateOffset);
    }

    [Fact]
    public void OffsetEarlier_WithOneNullBound_IsTheOtherWhicheverSide()
    {
        TimeBounds.Earlier(LateOffset, NoOffsetBound).Should().Be(LateOffset);
        TimeBounds.Earlier(NoOffsetBound, (DateTimeOffset?)LateOffset).Should().Be(LateOffset);
        TimeBounds.Earlier((DateTimeOffset?)EarlyOffset, NoOffsetBound).Should().Be(EarlyOffset);
        TimeBounds.Earlier(NoOffsetBound, (DateTimeOffset?)EarlyOffset).Should().Be(EarlyOffset);
    }

    [Fact]
    public void OffsetLater_OfTwoValues_IsTheLaterWhicheverSide()
    {
        TimeBounds.Later(EarlyOffset, LateOffset).Should().Be(LateOffset);
        TimeBounds.Later(LateOffset, EarlyOffset).Should().Be(LateOffset);
        TimeBounds.Later((DateTimeOffset?)EarlyOffset, (DateTimeOffset?)LateOffset).Should().Be(LateOffset);
        TimeBounds.Later((DateTimeOffset?)LateOffset, (DateTimeOffset?)EarlyOffset).Should().Be(LateOffset);
    }

    [Fact]
    public void OffsetEarlier_OfTwoValues_IsTheEarlierWhicheverSide()
    {
        TimeBounds.Earlier(EarlyOffset, LateOffset).Should().Be(EarlyOffset);
        TimeBounds.Earlier(LateOffset, EarlyOffset).Should().Be(EarlyOffset);
        TimeBounds.Earlier((DateTimeOffset?)EarlyOffset, (DateTimeOffset?)LateOffset).Should().Be(EarlyOffset);
        TimeBounds.Earlier((DateTimeOffset?)LateOffset, (DateTimeOffset?)EarlyOffset).Should().Be(EarlyOffset);
    }

    [Fact]
    public void OffsetLater_OfAValueAndAFloor_IsTheValueWhenThereIsNoFloor()
    {
        TimeBounds.Later(EarlyOffset, NoOffsetBound).Should().Be(EarlyOffset);
        TimeBounds.Later(EarlyOffset, (DateTimeOffset?)LateOffset).Should().Be(LateOffset);
        TimeBounds.Later(LateOffset, (DateTimeOffset?)EarlyOffset).Should().Be(LateOffset);
    }

    [Fact]
    public void OffsetEarlier_OfAValueAndACeiling_IsTheValueWhenThereIsNoCeiling()
    {
        TimeBounds.Earlier(LateOffset, NoOffsetBound).Should().Be(LateOffset);
        TimeBounds.Earlier(LateOffset, (DateTimeOffset?)EarlyOffset).Should().Be(EarlyOffset);
        TimeBounds.Earlier(EarlyOffset, (DateTimeOffset?)LateOffset).Should().Be(EarlyOffset);
    }

    [Fact]
    public void OffsetBounds_CompareByInstantNotByClockReading()
    {
        var sameInstantEast = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.FromHours(10));
        var laterInstantWest = new DateTimeOffset(2026, 3, 1, 1, 0, 0, TimeSpan.FromHours(-5));

        TimeBounds.Later(sameInstantEast, laterInstantWest).Should().Be(laterInstantWest);
        TimeBounds.Earlier(sameInstantEast, laterInstantWest).Should().Be(sameInstantEast);
    }

    private static readonly TimeSpan Short = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Long = TimeSpan.FromHours(2);

    [Fact]
    public void Longer_OfTwoLengths_IsTheLongerWhicheverSide()
    {
        TimeBounds.Longer(Short, Long).Should().Be(Long);
        TimeBounds.Longer(Long, Short).Should().Be(Long);
    }

    [Fact]
    public void Shorter_OfTwoLengths_IsTheShorterWhicheverSide()
    {
        TimeBounds.Shorter(Short, Long).Should().Be(Short);
        TimeBounds.Shorter(Long, Short).Should().Be(Short);
    }

    [Fact]
    public void Longer_AndShorter_OfEqualLengths_AreThatLength()
    {
        TimeBounds.Longer(Short, Short).Should().Be(Short);
        TimeBounds.Shorter(Short, Short).Should().Be(Short);
    }

    [Fact]
    public void Longer_AndShorter_ReadANegativeLengthAsShorterThanZero()
    {
        var behind = TimeSpan.FromMinutes(-3);

        TimeBounds.Longer(behind, TimeSpan.Zero).Should().Be(TimeSpan.Zero);
        TimeBounds.Longer(TimeSpan.Zero, behind).Should().Be(TimeSpan.Zero);
        TimeBounds.Shorter(behind, TimeSpan.Zero).Should().Be(behind);
        TimeBounds.Shorter(TimeSpan.Zero, behind).Should().Be(behind);
    }

    [Fact]
    public void DateLater_AndEarlier_OfTwoDays_AreTheLaterAndEarlierWhicheverSide()
    {
        var early = new DateOnly(2026, 3, 1);
        var late = early.AddDays(5);

        TimeBounds.Later(early, late).Should().Be(late);
        TimeBounds.Later(late, early).Should().Be(late);
        TimeBounds.Earlier(early, late).Should().Be(early);
        TimeBounds.Earlier(late, early).Should().Be(early);
    }
}
