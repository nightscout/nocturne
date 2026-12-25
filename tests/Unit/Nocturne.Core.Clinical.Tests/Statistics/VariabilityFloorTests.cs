using FluentAssertions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class VariabilityFloorTests
{
    private static readonly DateTime Start = new(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);

    private readonly StatisticsService _sut = new(TimeProvider.System);

    [Fact]
    public void TheVariabilityIndexAndTheGlycemicStatus_NeedReadingsWithinFifteenMinutes()
    {
        var close = Variability([(0, 200), (15, 200)]);
        close.GlycemicVariabilityIndex.Should().Be(1);
        close.PatientGlycemicStatus.Should().Be(200);

        var apart = Variability([(0, 200), (15.1, 200)]);
        apart.GlycemicVariabilityIndex.Should().BeNull();
        apart.PatientGlycemicStatus.Should().BeNull();
    }

    /// <summary>Four steps of five minutes, one of them over 15 mg/dL.</summary>
    [Fact]
    public void TimeInFluctuation_IsTheShareOfTheCloseSteps()
    {
        Variability([(0, 100), (5, 116), (10, 101), (15, 101), (20, 101)]).TimeInFluctuation.Should().Be(25);
    }

    [Fact]
    public void TimeInFluctuation_LeavesOutTheStepOverAGap()
    {
        Variability([(0, 100), (5, 116), (25, 200), (30, 200)]).TimeInFluctuation.Should().Be(50);
    }

    [Theory]
    [InlineData(6, 100d)]
    [InlineData(6.1, null)]
    public void TimeInFluctuation_CountsAStepOfAtMostSixMinutes(double minutes, double? expected)
    {
        Variability([(0, 100), (minutes, 160)]).TimeInFluctuation.Should().Be(expected);
    }

    [Fact]
    public void TimeInFluctuation_OfASensorWithReadingsFifteenMinutesApart_HasNoValue()
    {
        Variability(Every(15, count: 96 * 14)).TimeInFluctuation.Should().BeNull();
    }

    [Fact]
    public void TimeInFluctuation_OfOneDayWithCloseReadings_StandsForThePeriod()
    {
        var closeDay = Every(5, count: 288).ToList();
        var otherDays = Every(15, count: 96 * 13).Select(r => (r.Minute + 1450, r.Mgdl));

        // Every other step of the close day goes up or down by 20, and the rest are flat.
        Variability(closeDay).TimeInFluctuation.Should().Be(50.2);
        Variability(closeDay.Concat(otherDays)).TimeInFluctuation.Should().Be(50.2);
    }

    [Theory]
    [InlineData(21 * 60 + 59, null)]
    [InlineData(22 * 60, 60d)]
    [InlineData(24 * 60, 60d)]
    [InlineData(48 * 60, 30d)]
    public void MeanTotalDailyChange_NeedsReadingsThatSpanTwentyTwoHours(double lastMinute, double? expected)
    {
        Variability([(0, 100), (5, 140), (lastMinute, 120)]).MeanTotalDailyChange.Should().Be(expected);
    }

    /// <summary>The last of 92 readings 15 minutes apart is 22 hours and 45 minutes after the first.</summary>
    [Fact]
    public void MeanTotalDailyChange_OfTheDayTheClockGoesForward_HasAValue()
    {
        Variability(Every(15, count: 92)).MeanTotalDailyChange.Should().Be(46 * 20);
    }

    [Fact]
    public void Mage_NeedsAnExcursionThatCounts()
    {
        Variability([(0, 100), (5, 200)]).MeanAmplitudeGlycemicExcursions.Should().BeNull();
        Variability([(0, 100), (5, 100), (10, 100)]).MeanAmplitudeGlycemicExcursions.Should().BeNull();
        Variability([(0, 100), (5, 200), (10, 100)]).MeanAmplitudeGlycemicExcursions.Should().Be(100);
    }

    /// <summary>Goes up by 20 on every other step and back down on the next such step, and is flat between them.</summary>
    private static IEnumerable<(double Minute, double Mgdl)> Every(int minutes, int count) =>
        Enumerable.Range(0, count).Select(i => ((double)(i * minutes), i % 4 is 1 or 2 ? 120d : 100d));

    private GlycemicVariability Variability(IEnumerable<(double Minute, double Mgdl)> readings)
    {
        var entries = readings
            .Select(r => new SensorGlucose { Timestamp = Start.AddMinutes(r.Minute), Mgdl = r.Mgdl })
            .ToList();

        return _sut.CalculateGlycemicVariability(entries.Select(e => e.Mgdl), entries, TimeZoneInfo.Utc)!;
    }
}
