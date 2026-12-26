using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class GlucoseTraceFactsTests
{
    [Fact]
    public void BestDay_IsTheWholeDayWithTheMostTimeInRange()
    {
        var readings = Series(Date(1, 1), Date(1, 5), local => local.Day == 2
            ? 120 + 20 * Math.Sin(2 * Math.PI * (local.Hour * 60 + local.Minute) / 1440)
            : local.Hour is >= 12 and < 14 ? 200 : 120);

        var best = Compute(readings, Window(Date(1, 1), Date(1, 5))).BestDay;

        best.Should().NotBeNull();
        best!.Date.Should().Be(Date(1, 2));
        best.Day.Should().Be(1);
        best.TirPercent.Should().Be(100);
        best.Trace.Should().HaveCount(288);
        best.Low.Should().Be(new GlucosePoint(100, 18 * 60));
        best.High.Should().Be(new GlucosePoint(140, 6 * 60));
    }

    [Fact]
    public void BestDay_NeedsADayNinetyPercentCovered()
    {
        var readings = Series(Date(1, 1), Date(1, 5), local => local.Hour < 20 ? 120 : double.NaN);

        Compute(readings, Window(Date(1, 1), Date(1, 5))).BestDay.Should().BeNull();
    }

    [Fact]
    public void LongestRun_CrossesMidnight_AndIndexesTheDaysItSpans()
    {
        var from = new DateTime(2026, 1, 1, 18, 0, 0);
        var to = new DateTime(2026, 1, 2, 7, 0, 0);
        var readings = Series(Date(1, 1), Date(1, 3), local => local >= from && local < to ? 120 : 200);

        var run = Compute(readings, Window(Date(1, 1), Date(1, 3))).LongestRun;

        run.Should().NotBeNull();
        run!.Hours.Should().Be(13);
        run.Start.Should().Be(from);
        run.End.Should().Be(to);
        run.FirstDay.Should().Be(0);
        run.Trace.Should().HaveCount(2 * 288);
        run.RunFrom.Should().Be(18 * 12);
        run.RunTo.Should().Be(288 + 7 * 12 - 1);
    }

    [Fact]
    public void LongestRun_ShorterThanTwelveHours_DoesNotQualify()
    {
        var from = new DateTime(2026, 1, 1, 8, 0, 0);
        var readings = Series(Date(1, 1), Date(1, 2), local => local >= from && local < from.AddHours(11) ? 120 : 200);

        Compute(readings, Window(Date(1, 1), Date(1, 2))).LongestRun.Should().BeNull();
    }

    [Fact]
    public void LongestRun_EndsAtAGap()
    {
        var gap = new DateTime(2026, 1, 1, 12, 0, 0);
        var readings = Series(Date(1, 1), Date(1, 2), local => local >= gap && local < gap.AddMinutes(30) ? double.NaN : 120);

        var run = Compute(readings, Window(Date(1, 1), Date(1, 2))).LongestRun;

        run!.Start.Should().Be(gap.AddMinutes(30));
        run.End.Should().Be(new DateTime(2026, 1, 3));
    }

    [Fact]
    public void FullDays_CountsWholeDaysThatNeverLeftTheRange()
    {
        var spike = new DateTime(2026, 1, 2, 12, 0, 0);
        var readings = Series(Date(1, 1), Date(1, 3), local => local == spike ? 200 : 120);

        Compute(readings, Window(Date(1, 1), Date(1, 3))).FullDays!.Count.Should().Be(2);
    }

    [Fact]
    public void FullDays_NeedsAtLeastOne()
    {
        var readings = Series(Date(1, 1), Date(1, 3), local => local.Hour == 12 ? 200 : 120);

        Compute(readings, Window(Date(1, 1), Date(1, 3))).FullDays.Should().BeNull();
    }

    [Fact]
    public void TypicalDay_IsTheWholeDayNearestTheMedianDay()
    {
        var readings = Series(Date(1, 1), Date(1, 30), local => 100 + (local.Day - 1) * 2);

        var typical = Compute(readings, Window(Date(1, 1), Date(1, 30))).TypicalDay;

        typical.Should().NotBeNull();
        typical!.Day.Should().Be(14);
        typical.Date.Should().Be(Date(1, 15));
        typical.Trace.Should().OnlyContain(value => value == 128);
    }

    [Fact]
    public void TypicalDay_NeedsThirtyWholeDays()
    {
        var readings = Series(Date(1, 1), Date(1, 29), _ => 120);

        Compute(readings, Window(Date(1, 1), Date(1, 31))).TypicalDay.Should().BeNull();
    }

    [Theory]
    [InlineData(GlucoseUnit.Mmol, true)]
    [InlineData(GlucoseUnit.MgDl, false)]
    public void FlattestHour_UsesTheUnitsThreshold(GlucoseUnit unit, bool qualifies)
    {
        var readings = Series(Date(1, 1), Date(1, 1), local => local.Hour == 3
            ? 120 + (local.Minute / 5 % 2) * 5.2
            : 80 + local.Minute * 1.5);

        var flattest = Compute(readings, Window(Date(1, 1), Date(1, 1)), unit).FlattestHour;

        if (!qualifies)
        {
            flattest.Should().BeNull();
            return;
        }

        flattest.Should().NotBeNull();
        flattest!.StartMinute.Should().Be(180);
        flattest.MovedMgdl.Should().Be(5.2);
        flattest.Date.Should().Be(Date(1, 1));
        flattest.Trace.Should().HaveCount(288);
    }

    [Fact]
    public void FlattestHour_SkipsAStuckSensor()
    {
        var readings = Series(Date(1, 1), Date(1, 1), local => local.Hour switch
        {
            3 => 120,
            5 => 120 + (local.Minute / 5 % 2) * 4,
            _ => 80 + local.Minute * 1.5,
        });

        var flattest = Compute(readings, Window(Date(1, 1), Date(1, 1))).FlattestHour;

        flattest.Should().NotBeNull();
        flattest!.StartMinute.Should().Be(300);
        flattest.MovedMgdl.Should().Be(4);
    }

    [Fact]
    public void FlattestHour_IgnoresAFlatHourOutOfRange()
    {
        var readings = Series(Date(1, 1), Date(1, 1), local => local.Hour == 3 ? 250 : 80 + local.Minute * 1.5);

        Compute(readings, Window(Date(1, 1), Date(1, 1))).FlattestHour.Should().BeNull();
    }

    [Fact]
    public void BestNight_IsTheWholeNightWithTheMostTimeInRange()
    {
        var readings = Series(Date(1, 1), Date(1, 3), local => local.Hour == 3 && local.Day != 2 ? 200 : 120);

        var night = Compute(readings, Window(Date(1, 1), Date(1, 3))).BestNight;

        night.Should().NotBeNull();
        night!.Date.Should().Be(Date(1, 1));
        night.TirPercent.Should().Be(100);
        night.Trace.Should().HaveCount(108).And.OnlyContain(value => value == 120);
    }

    [Fact]
    public void BestNight_NeedsANightNinetyPercentCovered()
    {
        var readings = Series(Date(1, 1), Date(1, 3), local => local.Hour == 1 ? double.NaN : 120);

        Compute(readings, Window(Date(1, 1), Date(1, 3))).BestNight.Should().BeNull();
    }

    [Fact]
    public void BestDay_NamesTheSideOfAnExtremeThatIsAStandIn_AndPutsItBeforeAMeasuredOne()
    {
        var readings = Series(Date(1, 1), Date(1, 1), local => local switch
        {
            { Hour: 3 or 5, Minute: 0 } => 65,
            { Hour: 9 or 11, Minute: 0 } => 190,
            _ => 110,
        });
        foreach (var reading in readings.Where(r => r.Timestamp is { Hour: 5, Minute: 0 }))
            reading.OutsideSensorRange = SensorRangeSide.Below;
        foreach (var reading in readings.Where(r => r.Timestamp is { Hour: 11, Minute: 0 }))
            reading.OutsideSensorRange = SensorRangeSide.Above;

        var best = Compute(readings, Window(Date(1, 1), Date(1, 5))).BestDay!;

        best.Low.Should().Be(new GlucosePoint(65, 5 * 60, SensorRangeSide.Below));
        best.High.Should().Be(new GlucosePoint(190, 11 * 60, SensorRangeSide.Above));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadingsOfOneInstant_AreTheLowest_AndAStandInOfItsValueFirst(bool standInFirst)
    {
        var at = Date(1, 1).ToDateTime(new TimeOnly(6, 0));
        var standIn = At(at.AddSeconds(standInFirst ? 0 : 10), 39);
        standIn.OutsideSensorRange = SensorRangeSide.Below;

        var grid = Grid([At(at.AddSeconds(20), 150), At(at.AddSeconds(5), 39), standIn], Window(Date(1, 1), Date(1, 1)));

        grid.Count.Should().Be(1);
        grid.Mgdl[0].Should().Be(39);
        grid.Side[0].Should().Be(SensorRangeSide.Below);
    }
}
