using FluentAssertions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Statistics;

[Trait("Category", "Unit")]
public class BasalAnalysisTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>Midnight in New York.</summary>
    private static readonly DateTime Start = new(2026, 7, 6, 4, 0, 0, DateTimeKind.Utc);

    private static TempBasal Temp(
        double fromHours, double? toHours, double rate, double? scheduled = 1.0, TempBasalOrigin origin = TempBasalOrigin.Algorithm) => new()
        {
            StartTimestamp = Start.AddMinutes(Math.Round(fromHours * 60)),
            EndTimestamp = toHours is { } to ? Start.AddMinutes(Math.Round(to * 60)) : null,
            Rate = rate,
            ScheduledRate = scheduled,
            Origin = origin,
        };

    private static BasalAnalysisResponse Analyse(
        IEnumerable<TempBasal> temps, double days = 1, BasalInjection[]? doses = null, double? nowHours = null) =>
        new StatisticsService(TimeProvider.System).CalculateBasalAnalysis(
            temps, PumpSuspensions.None, Start, Start.AddDays(days), Start.AddHours(nowHours ?? days * 24).ToMills(), NewYork, doses);

    [Fact]
    public void ThePercentilesOfAnHour_WeighEachRateByTheTimeItRan()
    {
        // Out of order: 1.0 U/h ran for 30 minutes of the hour, and 0.2, 0.4, 0.6, 1.4 and 1.8 for 6 minutes each.
        var hour = Analyse(
        [
            Temp(8.0, 8.1, 1.8), Temp(8.1, 8.2, 0.4), Temp(8.2, 8.7, 1.0), Temp(8.7, 8.8, 0.2), Temp(8.8, 8.9, 1.4), Temp(8.9, 9.0, 0.6),
        ]).HourlyPercentiles[8];

        (hour.P10, hour.P25, hour.Median, hour.P75, hour.P90, hour.Count).Should().Be((0.2, 0.6, 1.0, 1.0, 1.4, 6));
    }

    [Fact]
    public void ATempAtTheScheduledRate_IsNeitherHighNorLow()
    {
        var temps = Analyse([Temp(0, 1, 1.0), Temp(1, 2, 1.1), Temp(2, 3, 0.9), Temp(3, 4, 0)]).TempBasalInfo;

        (temps.Total, temps.HighTemps, temps.LowTemps, temps.ZeroTemps).Should().Be((4, 1, 1, 1));
    }

    [Theory]
    [InlineData(TempBasalOrigin.Scheduled)]
    [InlineData(TempBasalOrigin.Inferred)]
    [InlineData(TempBasalOrigin.ExtendedBolus)]
    public void WhatIsNotATempAdjustment_IsNotCountedAsATemp(TempBasalOrigin origin)
    {
        var analysis = Analyse([Temp(0, 1, 2.0, origin: origin), Temp(1, 2, 2.0)]);

        (analysis.Stats.Count, analysis.TempBasalInfo.Total, analysis.TempBasalInfo.HighTemps).Should().Be((2, 1, 1));
    }

    [Fact]
    public void TempsPerDay_KeepsThePartOfADay()
    {
        Analyse([Temp(0, 1, 2.0), Temp(5, 6, 2.0), Temp(30, 31, 2.0)], days: 2).TempBasalInfo.PerDay.Should().Be(1.5);
    }

    [Fact]
    public void ATempThatEndsWhereTheWindowStarts_IsNotInIt()
    {
        Analyse([Temp(-0.5, 0, 2.0), Temp(1, 2, 2.0)]).TempBasalInfo.Total.Should().Be(1);
    }

    [Fact]
    public void ATempOfUnknownRate_LowersNoRate()
    {
        var unknown = Temp(1, 2, 0);
        unknown.Rate = null;

        var stats = Analyse([Temp(0, 1, 1.0), unknown]).Stats;

        (stats.AvgRate, stats.MinRate, stats.TotalDelivered).Should().Be((1.0, 1.0, 1.0));
    }

    [Fact]
    public void WithNothingDelivered_TheAverageRateIsZero()
    {
        Analyse([]).Stats.AvgRate.Should().Be(0);
    }

    /// <summary>
    /// Doses of 24 U that act for 24 hours, 1 U/h, from 10:00 one day before to 10:00 and again from 12:00, beside temps
    /// that start in, at the end of and between them.
    /// </summary>
    [Fact]
    public void InjectionsBesideAPump_AddTheirRateOnlyWhileTheyAct()
    {
        var analysis = Analyse(
            [Temp(2, 4, 0.5), Temp(9, 10, 0.5), Temp(10, 11, 2.0), Temp(11.5, 13, 0.5), Temp(20, 21, 3.0)],
            doses: [new BasalInjection { Timestamp = Start.AddHours(-14), Units = 24 }, new BasalInjection { Timestamp = Start.AddHours(12), Units = 24 }]);

        analysis.Stats.TotalDelivered.Should().Be(10 + 12 + 1 + 0.5 + 2 + 0.75 + 3);
        analysis.HourlyPercentiles.Where(h => h.Count > 0).Select(h => (h.Hour, h.P10, h.P90)).Should().Equal(
            [
                (0, 1, 1), (1, 1, 1), (2, 1.5, 1.5), (3, 1.5, 1.5), (4, 1, 1), (5, 1, 1), (6, 1, 1), (7, 1, 1), (8, 1, 1),
                (9, 1.5, 1.5), (10, 2, 2), (11, 0.5, 0.5), (12, 1.5, 1.5),
                .. Enumerable.Range(13, 7).Select(h => (h, 1.0, 1.0)), (20, 4, 4), (21, 1, 1), (22, 1, 1), (23, 1, 1),
            ]);
    }

    [Fact]
    public void APumpThatRunsOnAfterTheLastDoseHasActed_KeepsItsOwnRate()
    {
        // 24 U over 24 hours, the last 10 of them in the window.
        var stats = Analyse(
            [Temp(0, 12, 1.0), Temp(12, 24, 1.0)], doses: [new BasalInjection { Timestamp = Start.AddHours(-14), Units = 24 }]).Stats;

        (stats.TotalDelivered, stats.MinRate, stats.MaxRate).Should().Be((34.0, 1.0, 2.0));
    }

    [Fact]
    public void ADoseStillActing_IsOneDelivery_AndRunsOnlyUpToNow()
    {
        // 24 U over 24 hours, 6 hours of it past.
        var stats = Analyse([], doses: [new BasalInjection { Timestamp = Start, Units = 24 }], nowHours: 6).Stats;

        (stats.Count, stats.TotalDelivered, stats.AvgRate).Should().Be((1, 6.0, 1.0));
    }
}
