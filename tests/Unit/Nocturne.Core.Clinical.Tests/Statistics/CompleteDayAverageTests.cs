using Nocturne.Core.Clinical.Statistics;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class CompleteDayAverageTests
{
    private static readonly DateOnly First = new(2026, 6, 1);

    private static IEnumerable<(DateOnly Day, double Total)> Month(params double[] totals) =>
        Enumerable.Range(0, 30).Select(i => (First.AddDays(i), i < totals.Length ? totals[i] : 0));

    [Fact]
    public void TheDayInProgress_IsInNeitherTheSumNorTheCount()
    {
        StatisticsService.CompleteDayAverage(Month(30, 40, 5), First.AddDays(2)).Should().Be(35);
    }

    [Fact]
    public void ACompleteDayWithNothingRecorded_IsCounted()
    {
        StatisticsService.CompleteDayAverage(Month(30, 0, 30), First.AddDays(3)).Should().Be(20);
    }

    [Fact]
    public void OnTheFirstOfTheMonth_ThereIsNoAverage()
    {
        StatisticsService.CompleteDayAverage(Month(12), First).Should().BeNull();
    }

    [Fact]
    public void AMonthThatIsOver_IsAveragedOverAllOfIt()
    {
        StatisticsService.CompleteDayAverage(Month(60), First.AddMonths(2)).Should().Be(2);
    }
}
