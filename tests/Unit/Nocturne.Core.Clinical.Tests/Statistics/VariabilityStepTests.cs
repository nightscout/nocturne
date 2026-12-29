using FluentAssertions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class VariabilityStepTests
{
    private static readonly DateTime Start = new(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);

    private readonly StatisticsService _sut = new(TimeProvider.System);

    /// <summary>Steps of 20 mg/dL over 15 minutes and 1 second: the root of 15.02 squared plus 400, over 15.02.</summary>
    [Fact]
    public void StepsOfAFifteenMinuteSensorSomeSecondsLate_HaveAVariabilityIndexAndAGlycemicStatus()
    {
        var late = Variability(Enumerable.Range(0, 96).Select(i => (i * (15 + 1 / 60d), i % 2 == 0 ? 200d : 220d)));

        late.GlycemicVariabilityIndex.Should().Be(1.67);
        late.PatientGlycemicStatus.Should().BeApproximately(1.67 * 210, 1);
    }

    [Fact]
    public void AFifteenMinuteSensorThatJittersBySeconds_CountsItsLateSteps()
    {
        Variability([(0, 100), (15 - 1 / 60d, 100), (30, 120)]).GlycemicVariabilityIndex.Should().Be(1.33);
    }

    [Theory]
    [InlineData(17, true)]
    [InlineData(17.1, false)]
    [InlineData(30, false)]
    public void AStepOverAGap_DoesNotCount(double minutes, bool counts)
    {
        var index = Variability([(0, 100), (5, 100), (5 + minutes, 200)]).GlycemicVariabilityIndex;

        if (counts)
            index.Should().BeGreaterThan(4);
        else
            index.Should().Be(1);
    }

    private GlycemicVariability Variability(IEnumerable<(double Minute, double Mgdl)> readings)
    {
        var entries = readings
            .Select(r => new SensorGlucose { Timestamp = Start.AddMinutes(r.Minute), Mgdl = r.Mgdl })
            .ToList();

        return _sut.CalculateGlycemicVariability(entries.Select(e => e.Mgdl), entries, TimeZoneInfo.Utc)!;
    }
}
