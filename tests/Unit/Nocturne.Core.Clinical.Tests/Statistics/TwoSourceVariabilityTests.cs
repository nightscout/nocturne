using FluentAssertions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class TwoSourceVariabilityTests
{
    private static readonly DateTime Start = new(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc);

    private readonly StatisticsService _sut = new(TimeProvider.System);

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(30)]
    public void FlatGlucoseFromTwoSourcesThatDisagree_GivesNoChange(int secondsApart)
    {
        var result = Variability(WithSecondSource(Enumerable.Repeat(100d, 288), offset: 60, secondsApart));

        result.GlycemicVariabilityIndex.Should().Be(1);
        result.LabilityIndex.Should().Be(0);
        result.MeanTotalDailyChange.Should().Be(0);
        result.TimeInFluctuation.Should().Be(0);
    }

    /// <summary>The second source is 5 to 45 mg/dL higher, and in range the lower reading stands for the moment.</summary>
    [Fact]
    public void ASecondSourceThatReadsHigherInRange_LeavesTheFiguresOfTheFirst()
    {
        double[] values = [100, 120, 110, 130, 130, 110];

        var one = Variability(values.Select((mgdl, i) => (i * 300, mgdl)));
        var two = Variability(values.SelectMany((mgdl, i) => new[] { (i * 300, mgdl), (i * 300 + 12, mgdl + 5 + 20 * (i % 3)) }));

        // Steps of 20, 10, 20, 0 and 20, five minutes apart: sqrt(1300 / 5), and three of the five steps over 15.
        one.LabilityIndex.Should().Be(16.1);
        one.TimeInFluctuation.Should().Be(60);
        one.GlycemicVariabilityIndex.Should().Be(3.12);

        two.LabilityIndex.Should().Be(one.LabilityIndex);
        two.TimeInFluctuation.Should().Be(one.TimeInFluctuation);
        two.GlycemicVariabilityIndex.Should().Be(one.GlycemicVariabilityIndex);
    }

    /// <summary>PGS is GVI times the mean times the share of time out of range, so with a GVI of 1 it is 300 here.</summary>
    [Fact]
    public void ThePatientGlycemicStatus_TakesTheFoldedVariabilityIndex()
    {
        var result = Variability(WithSecondSource(Enumerable.Repeat(270d, 24), offset: 60, secondsApart: 12));

        result.PatientGlycemicStatus.Should().Be(300);
    }

    [Fact]
    public void ReadingsOutOfOrder_GiveTheSameFigures()
    {
        double[] values = [100, 120, 110, 130, 130, 110];
        var ordered = WithSecondSource(values, offset: 40, secondsApart: 12).ToList();

        var shuffled = Variability(ordered.Where((_, i) => i % 3 == 0).Concat(ordered.Where((_, i) => i % 3 != 0)));

        shuffled.LabilityIndex.Should().Be(16.1);
        shuffled.GlycemicVariabilityIndex.Should().Be(3.12);
        shuffled.TimeInFluctuation.Should().Be(60);
    }

    /// <summary>Up 20 and down 20 on each second step of a day: 144 changes of 20.</summary>
    [Fact]
    public void TheDailyChange_CountsAMomentOnceInAnyOrder()
    {
        var values = Enumerable.Range(0, 288).Select(i => i % 4 is 1 or 2 ? 120d : 100d);
        var ordered = WithSecondSource(values, offset: 40, secondsApart: 12).ToList();

        Variability(ordered).MeanTotalDailyChange.Should().Be(2880);
        Variability(ordered.Where((_, i) => i % 3 == 0).Concat(ordered.Where((_, i) => i % 3 != 0)))
            .MeanTotalDailyChange.Should().Be(2880);
    }

    [Fact]
    public void ASecondSourceSecondsLater_IsNoStepOfASensorWithReadingsFifteenMinutesApart()
    {
        var result = Variability(Enumerable.Range(0, 96).SelectMany(i => new[] { (i * 900, 100d), (i * 900 + 12, 160d) }));

        result.TimeInFluctuation.Should().BeNull();
        result.GlycemicVariabilityIndex.Should().Be(1);
    }

    [Fact]
    public void AReadingWithoutATime_IsLeftOut()
    {
        var readings = Enumerable.Range(0, 288)
            .Select(i => new SensorGlucose { Timestamp = Start.AddMinutes(i * 5), Mgdl = 100 })
            .Append(new SensorGlucose { Timestamp = DateTime.UnixEpoch, Mgdl = 200 })
            .ToList();

        var result = _sut.CalculateGlycemicVariability(readings.Select(r => r.Mgdl), readings, TimeZoneInfo.Utc)!;

        result.LabilityIndex.Should().Be(0);
        result.MeanTotalDailyChange.Should().Be(0);
        result.GlycemicVariabilityIndex.Should().Be(1);
    }

    private static IEnumerable<(int Second, double Mgdl)> WithSecondSource(
        IEnumerable<double> values, double offset, int secondsApart) =>
        values.SelectMany((mgdl, i) => new[] { (i * 300, mgdl), (i * 300 + secondsApart, mgdl + offset) });

    private GlycemicVariability Variability(IEnumerable<(int Second, double Mgdl)> readings)
    {
        var entries = readings
            .Select(r => new SensorGlucose { Timestamp = Start.AddSeconds(r.Second), Mgdl = r.Mgdl })
            .ToList();

        return _sut.CalculateGlycemicVariability(entries.Select(e => e.Mgdl), entries, TimeZoneInfo.Utc)!;
    }
}
