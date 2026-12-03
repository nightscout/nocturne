using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class GlucoseGrowthFactsTests
{
    /// <summary>
    /// 200 days of data from 1 January: the first 90 out of range the first half of each day, the
    /// last 90 the first quarter, the 20 between them in range.
    /// </summary>
    private static List<SensorGlucose> Improving(bool reversed = false, double lateValue = 200)
    {
        var first = Date(1, 1);
        return Series(first, first.AddDays(199), local =>
        {
            var day = DateOnly.FromDateTime(local).DayNumber - first.DayNumber;
            var minute = local.Hour * 60 + local.Minute;
            var early = day < 90;
            var late = day >= 110;
            if (reversed)
                (early, late) = (late, early);
            if (late && minute < 360)
                return lateValue;
            return early && minute < 720 ? 200 : 120;
        });
    }

    [Fact]
    public void Growth_ReportsEachFigureThatImprovedByAClinicalStep()
    {
        var growth = Compute(Improving(), Year).Growth;

        growth.Should().Equal(
            new GrowthFact(GrowthFigure.TimeInRange, 50, 75, GrowthDirection.Up),
            new GrowthFact(GrowthFigure.TimeAbove, 50, 25, GrowthDirection.Down),
            new GrowthFact(GrowthFigure.Gmi, 7.1, 6.7, GrowthDirection.Down));
    }

    [Fact]
    public void Growth_LeavesOutTimeInRangeAndGmiWhenLowsRose()
    {
        var growth = Compute(Improving(lateValue: 60), Year).Growth;

        growth.Should().Equal(new GrowthFact(GrowthFigure.TimeAbove, 50, 0, GrowthDirection.Down));
    }

    [Fact]
    public void Growth_NeverReportsAFigureThatGotWorse()
    {
        Compute(Improving(reversed: true), Year).Growth.Should().BeEmpty();
    }

    [Fact]
    public void Growth_NeedsDataOn180Days()
    {
        var readings = Improving().Where(reading => reading.Timestamp < new DateTime(2026, 6, 29, 0, 0, 0, DateTimeKind.Utc)).ToList();

        Compute(readings, Year).Growth.Should().BeEmpty();
    }

    [Fact]
    public void Growth_ComparesTheFirstAndLastDaysWithData_NotTheWindowsEnds()
    {
        var readings = Improving()
            .Select(reading => Reading(reading.Timestamp.AddDays(100), reading.Mgdl))
            .ToList();

        Compute(readings, Year).Growth.Should().HaveCount(3);
    }
}
