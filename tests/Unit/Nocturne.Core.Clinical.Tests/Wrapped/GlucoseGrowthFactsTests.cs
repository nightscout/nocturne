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
    public void Growth_LeavesOutEveryGainLowsCanBuyWhenLowsRose()
    {
        Compute(Improving(lateValue: 60), Year).Growth.Should().BeEmpty(
            "time above fell only because the time it left went low");
    }

    [Fact]
    public void Growth_KeepsALowerCvWhenLowsRose()
    {
        var first = Date(1, 1);
        var readings = Series(first, first.AddDays(199), local =>
        {
            var day = DateOnly.FromDateTime(local).DayNumber - first.DayNumber;
            var minute = local.Hour * 60 + local.Minute;
            if (day < 90)
                return minute < 720 ? 240 : 90;
            if (day < 110)
                return 120;
            return minute < 60 ? 65 : 110;
        });

        Compute(readings, Year).Growth.Select(g => g.Figure).Should().Equal(
            [GrowthFigure.Cv], "a narrower spread is not bought with lows, which widen it; the other gains are");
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
