using FluentAssertions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class SiteChangeImpactTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsIncludeDuplicateEndpointsAndExcludeAdjacentReadings(bool reverse)
    {
        var change = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var readings = Enumerable.Range(0, 100).Select(i => new SensorGlucose
        {
            Timestamp = change.AddDays(30).AddMinutes(i),
            Mgdl = 200,
        }).ToList();
        foreach (var (timestamp, glucose) in new[]
        {
            (change.AddHours(-1), 110.0), (change, 120.0), (change.AddHours(1), 130.0),
        })
        {
            readings.Add(new SensorGlucose { Timestamp = timestamp, Mgdl = glucose });
            readings.Add(new SensorGlucose { Timestamp = timestamp, Mgdl = glucose });
        }
        readings.Add(new SensorGlucose { Timestamp = change.AddHours(-1).AddMilliseconds(-1), Mgdl = 300 });
        readings.Add(new SensorGlucose { Timestamp = change.AddHours(1).AddMilliseconds(1), Mgdl = 300 });
        if (reverse) readings.Reverse();
        var events = new[]
        {
            new DeviceEvent { Timestamp = change, EventType = DeviceEventType.SiteChange },
            new DeviceEvent { Timestamp = change.AddDays(10), EventType = DeviceEventType.PodChange },
        };

        var result = new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact(readings, events, 1, 1, 30);

        result.SiteChangeCount.Should().Be(2);
        result.DataPoints.Select(p => p.MinutesFromChange).Should().Equal(-60, 0, 30);
        result.DataPoints.Select(p => p.Count).Should().Equal(2, 2, 2);
        result.DataPoints.Select(p => p.AverageGlucose).Should().Equal(110, 120, 130);
    }

    [Theory]
    [InlineData(DeviceEventType.PodActivated)]
    [InlineData(DeviceEventType.CannulaChange)]
    public void CountsEveryKindThatRenewsTheSite(DeviceEventType kind)
    {
        var change = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var events = new[]
        {
            new DeviceEvent { Timestamp = change, EventType = kind },
            new DeviceEvent { Timestamp = change.AddDays(10), EventType = kind },
        };

        var result = new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact([], events);

        result.SiteChangeCount.Should().Be(2);
        result.AverageDaysBetweenChanges.Should().Be(10);
    }

    [Fact]
    public void APodChangeAndItsActivationAreOneChangeAnchoredAtTheFirstRecord()
    {
        var change = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var readings = Enumerable.Range(0, 100)
            .Select(i => new SensorGlucose { Timestamp = change.AddDays(30).AddMinutes(i), Mgdl = 200 })
            .ToList();
        readings.Add(new SensorGlucose { Timestamp = change.AddMinutes(5), Mgdl = 120 });
        var events = new[]
        {
            new DeviceEvent { Timestamp = change, EventType = DeviceEventType.PodChange },
            new DeviceEvent { Timestamp = change.AddMinutes(20), EventType = DeviceEventType.PodActivated },
            new DeviceEvent { Timestamp = change.AddDays(5), EventType = DeviceEventType.SensorStart },
            new DeviceEvent { Timestamp = change.AddDays(10), EventType = DeviceEventType.PodChange },
            new DeviceEvent { Timestamp = change.AddDays(10).AddMinutes(20), EventType = DeviceEventType.PodActivated },
        };

        var result = new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact(readings, events, 1, 1, 30);

        result.SiteChangeCount.Should().Be(2);
        result.AverageDaysBetweenChanges.Should().Be(10);
        result.DataPoints.Select(p => (p.MinutesFromChange, p.Count)).Should().Equal((0, 1));
    }

    [Fact]
    public void ServesTheConsensusEdgesTheChartDrawsItsTargetRangeBetween()
    {
        var result = new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact([], []);

        result.Thresholds.Should().BeEquivalentTo(new StatisticsService(TimeProvider.System).HourlyBandThresholds(TargetGroups.Default));
        result.Thresholds.VeryLow.Should().Be(54);
        result.Thresholds.TargetBottom.Should().Be(70);
        result.Thresholds.TargetTop.Should().Be(180);
        result.Thresholds.VeryHigh.Should().Be(250);
    }

    [Fact]
    public void AMedianAndAnAverage_SayWhenTheyRestOnReadingsPastTheSensorsRange()
    {
        var change = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SensorGlucose At(int minute, double mgdl, SensorRangeSide? side = null) =>
            new() { Timestamp = change.AddMinutes(minute), Mgdl = mgdl, OutsideSensorRange = side };
        var readings = Enumerable.Range(0, 100).Select(i => At(30 * 24 * 60 + i, 200)).ToList();
        readings.AddRange([At(-50, 100), At(-45, 110), At(-40, 120)]);
        readings.AddRange([At(5, 100), At(10, 401, SensorRangeSide.Above), At(15, 401, SensorRangeSide.Above), At(40, 39, SensorRangeSide.Below)]);
        var events = new[]
        {
            new DeviceEvent { Timestamp = change, EventType = DeviceEventType.SiteChange },
            new DeviceEvent { Timestamp = change.AddDays(10), EventType = DeviceEventType.SiteChange },
        };

        var result = new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact(readings, events, 1, 1, 30);

        result.DataPoints.Select(p => (p.MinutesFromChange, p.OutsideSensorRange?.P10, p.OutsideSensorRange?.P50)).Should().Equal(
            (-60, null, null), (0, null, SensorRangeSide.Above), (30, SensorRangeSide.Below, SensorRangeSide.Below));
        result.Summary.BeforeOutsideSensorRange.Should().BeNull();
        result.Summary.AfterOutsideSensorRange.Should().Be(new Nocturne.Core.Models.SensorRangeShare(25, 50));
    }

    private static SiteChangeImpactAnalysis ManyWindows(int readingCount, int changeCount)
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var readings = Enumerable.Repeat(new SensorGlucose { Timestamp = start.AddHours(100), Mgdl = 120 }, readingCount);
        var events = Enumerable.Range(0, changeCount)
            .Select(i => new DeviceEvent { Timestamp = start.AddHours(3 * i), EventType = DeviceEventType.SiteChange });
        return new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact(readings, events, 168, 168, 30);
    }

    [Fact]
    public void TheWindowsOfAllChanges_HoldTheirMostReadings_AndNoMore()
    {
        const int changes = 50;
        const int readings = StatisticsService.MaxSiteChangeReadings / changes;

        ManyWindows(readings, changes).DataPoints.Sum(p => p.Count).Should().Be(StatisticsService.MaxSiteChangeReadings);
        FluentActions.Invoking(() => ManyWindows(readings + 1, changes)).Should().Throw<InputRefusedException>();
    }
}
