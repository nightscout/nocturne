using FluentAssertions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// CONGA over two hours, as McDonnell et al. (Diabetes Technol Ther 2005;7:253) define it: the standard deviation of
/// the differences between readings two hours apart.
/// </summary>
public class CongaTests
{
    private static readonly DateTime Start = new(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc);

    private readonly StatisticsService _sut = new(TimeProvider.System);

    [Fact]
    public void ASteadyRise_IsZero()
    {
        var rise = Every(5, count: 72, minute => 100 + minute / 5);

        Conga(rise).Should().Be(0);
    }

    [Fact]
    public void ASteadyRiseWithAGap_IsZero()
    {
        var rise = Every(5, count: 96, minute => 100 + minute / 5)
            .Where(r => r.Minute is < 180 or >= 240);

        Conga(rise).Should().Be(0);
    }

    /// <summary>Differences of 10, 20 and 30: the mean is 20 and the sample SD is sqrt(200 / 2) = 10.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(15)]
    public void TheLagIsTwoHours_WhateverTheSensorInterval(int interval)
    {
        Conga([
            (0, 100), (interval, 100), (2 * interval, 100),
            (120, 110), (120 + interval, 120), (120 + 2 * interval, 130),
        ]).Should().Be(10);
    }

    /// <summary>The readings at 5 and 135 minutes have no partner. The differences left are 10 and 30: SD sqrt(200).</summary>
    [Fact]
    public void AReadingWithoutAPartnerTwoHoursAway_IsLeftOut()
    {
        Conga([(0, 100), (5, 300), (10, 100), (120, 110), (130, 130), (135, 400)]).Should().Be(14.1);
    }

    /// <summary>The first pair differs by 10. The second, by 30, counts only when its lag is within 2.5 minutes of two hours.</summary>
    [Theory]
    [InlineData(117.4, 0)]
    [InlineData(117.5, 14.1)]
    [InlineData(122.5, 14.1)]
    [InlineData(122.6, 0)]
    public void ALagNearTwoHours_CountsWithinHalfASensorInterval(double lag, double expected)
    {
        Conga([(0, 100), (30, 100), (120, 110), (30 + lag, 130)]).Should().Be(expected);
    }

    /// <summary>Differences of 10 and 30, where the reading nearest to two hours is used.</summary>
    [Theory]
    [InlineData(148, 151)]
    [InlineData(149, 152)]
    public void OfSeveralReadingsNearTwoHours_TheNearestIsThePartner(double before, double after)
    {
        var (beforeMgdl, afterMgdl) = 150 - before < after - 150 ? (130, 250) : (250, 130);

        Conga([(0, 100), (30, 100), (120, 110), (before, beforeMgdl), (after, afterMgdl)]).Should().Be(14.1);
    }

    [Fact]
    public void ReadingsOutOfOrder_GiveTheSameFigure()
    {
        Conga([(130, 130), (0, 100), (125, 120), (10, 100), (120, 110), (5, 100)]).Should().Be(10);
    }

    /// <summary>Two uploaders send every reading: the differences are 10, 10, 20, 20, 30 and 30, with SD sqrt(400 / 5).</summary>
    [Fact]
    public void ReadingsSentTwice_StillFindTheirPartners()
    {
        (double, double)[] once = [(0, 100), (5, 100), (10, 100), (120, 110), (125, 120), (130, 130)];

        Conga(once.SelectMany(r => new[] { r, r })).Should().Be(8.9);
    }

    [Fact]
    public void FewerThanTwoPairs_AreZero()
    {
        Conga([(0, 100), (5, 140), (120, 180)]).Should().Be(0);
    }

    private static IEnumerable<(double Minute, double Mgdl)> Every(int minutes, int count, Func<int, double> mgdl) =>
        Enumerable.Range(0, count).Select(i => ((double)(i * minutes), mgdl(i * minutes)));

    private double Conga(IEnumerable<(double Minute, double Mgdl)> readings)
    {
        var entries = readings
            .Select(r => new SensorGlucose { Timestamp = Start.AddMinutes(r.Minute), Mgdl = r.Mgdl })
            .ToList();

        return _sut.CalculateGlycemicVariability(entries.Select(e => e.Mgdl), entries, TimeZoneInfo.Utc)!
            .ContinuousOverlappingNetGlycemicAction;
    }
}
