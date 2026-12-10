using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.SyntheticGlucose;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class GlucoseRecoveryFactsTests
{
    private static readonly DateTime Jan1 = new(2026, 1, 1);

    /// <summary>Two days at 120 with a low every three hours from 01:00, each <paramref name="lowMinutes"/> long.</summary>
    private static List<SensorGlucose> Lows(int count, int lowMinutes = 20, Func<int, bool>? gapAfter = null) =>
        Series(Date(1, 1), Date(1, 2), local =>
        {
            var sinceStart = (local - Jan1).TotalMinutes;
            for (var low = 0; low < count; low++)
            {
                var start = 60 + low * 180;
                if (sinceStart >= start && sinceStart < start + lowMinutes)
                    return 60;
                if (gapAfter?.Invoke(low) == true && sinceStart >= start + lowMinutes && sinceStart < start + lowMinutes + 60)
                    return double.NaN;
            }
            return 120;
        });

    [Fact]
    public void ComingBack_MeasuresEachLowToTheFirstReadingBackInRange()
    {
        var back = Compute(Lows(5), Window(Date(1, 1), Date(1, 2))).ComingBack;

        back.Should().NotBeNull();
        back!.Lows.Should().Be(5);
        back.MedianMinutes.Should().Be(20);
        back.Recoveries.Should().Equal(20, 20, 20, 20, 20);
    }

    [Fact]
    public void ComingBack_NeedsFiveLows()
    {
        Compute(Lows(4), Window(Date(1, 1), Date(1, 2))).ComingBack.Should().BeNull();
    }

    [Fact]
    public void ComingBack_CountsALowThatEndsInAGap_WithoutARecovery()
    {
        var back = Compute(Lows(6, gapAfter: low => low == 5), Window(Date(1, 1), Date(1, 2))).ComingBack;

        back.Should().NotBeNull();
        back!.Lows.Should().Be(6);
        back.Recoveries.Should().HaveCount(5);
    }

    [Fact]
    public void ComingBack_TakesTheMedianOfDifferentRecoveries()
    {
        var readings = Lows(5, lowMinutes: 20)
            .Select(reading =>
            {
                var minutes = (reading.Timestamp - Jan1).TotalMinutes;
                return minutes is >= 620 and < 630 ? Reading(reading.Timestamp, 60) : reading;
            })
            .ToList();

        var back = Compute(readings, Window(Date(1, 1), Date(1, 2))).ComingBack;

        back!.Recoveries.Should().Equal(20, 20, 20, 30, 20);
        back.MedianMinutes.Should().Be(20);
    }
}
