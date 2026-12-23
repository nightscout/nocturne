using Nocturne.Core.Clinical.Statistics;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class GlucoseCadenceTests
{
    [Theory]
    [InlineData(new double[] { 9, 2, 7, 4, 100, 3, 8, 1, 6 }, 4, 5, "the median of eight unsorted neighbours, not of the interval itself")]
    [InlineData(new double[] { 9, 2, 100, 7, 4 }, 2, 5.5, "the midpoint of the two in the middle when the count is even")]
    [InlineData(new double[] { 9, 2, 100, 7, 45 }, 2, 7, "an interval too long to be a cadence is no evidence")]
    [InlineData(new double[] { 30, 1, 6, 2, 5 }, 5, 3.5, "after the last reading only the four intervals before it count")]
    [InlineData(new double[] { 16, 17, 17, 16 }, 1, 15, "a cadence is capped")]
    [InlineData(new double[] { 12 }, 0, 5, "no neighbour leaves the default")]
    [InlineData(new double[] { }, 0, 5, "an empty series leaves the default")]
    public void TheLocalCadence_IsTheMedianOfTheNeighbouringIntervals(
        double[] intervals, int index, double expected, string because) =>
        GlucoseCadence.LocalCadenceMinutes(intervals, index).Should().Be(expected, because);
}
