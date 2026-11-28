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
}
