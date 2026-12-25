using Nocturne.Core.Clinical.LoopAnalysis;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class IntervalSetTests
{
    [Fact]
    public void AnIntervalThatEndsAtItsOwnStart_IsNothing()
    {
        var set = IntervalSet.Of([new MillsInterval(5, 5), new MillsInterval(10, 20)]);

        set.Intervals.Should().Equal(new MillsInterval(10, 20));
        set.Overlaps(0, 10).Should().BeFalse();
    }

    [Theory]
    [InlineData(10, 20, true)]
    [InlineData(12, 20, true)]
    [InlineData(12, 21, false)]
    [InlineData(9, 20, false)]
    [InlineData(20, 25, false)]
    [InlineData(30, 40, false)]
    public void Covers_AsksForTheWholeStretch_AlsoPastTheLastInterval(long from, long to, bool covered)
    {
        IntervalSet.Of(10, 20).Covers(from, to).Should().Be(covered);
    }
}
