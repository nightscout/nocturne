using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.WrappedTherapyFixtures;

namespace Nocturne.Core.Clinical.Tests.Devices;

public class DeviceChangesTests
{
    [Fact]
    public void AChangeLoggedTwiceIsOneChangeAtItsFirstRecord()
    {
        DeviceChanges.Of(LegacyConsumableKind.Reservoir,
            [
                Event(At(4, 9), DeviceEventType.InsulinChange),
                Event(At(1, 8, 30), DeviceEventType.ReservoirChange),
                Event(At(1, 8), DeviceEventType.InsulinChange),
            ])
            .Should().Equal(At(1, 8), At(4, 9));
    }

    [Theory]
    [InlineData(120, 1)]
    [InlineData(121, 2)]
    public void TwoRecordsAreTwoChangesOnceMoreThanTwoHoursApart(int minutes, int changes)
    {
        DeviceChanges.Of(LegacyConsumableKind.Site,
            [Event(At(1, 8), DeviceEventType.SiteChange), Event(At(1, 8, minutes), DeviceEventType.SiteChange)])
            .Should().HaveCount(changes);
    }

    [Fact]
    public void SitesMeasureTheGapFromTheRecordBeforeAndSensorsFromTheFirstRecord()
    {
        DeviceChanges.Of(LegacyConsumableKind.Site,
            [
                Event(At(1, 8), DeviceEventType.PodChange),
                Event(At(1, 9, 30), DeviceEventType.PodActivated),
                Event(At(1, 11), DeviceEventType.SiteChange),
            ])
            .Should().Equal(At(1, 8));
        DeviceChanges.Of(LegacyConsumableKind.Sensor,
            [
                Event(At(1, 8), DeviceEventType.SensorChange),
                Event(At(1, 9, 30), DeviceEventType.SensorStart),
                Event(At(1, 11), DeviceEventType.SensorStart),
            ])
            .Should().Equal(At(1, 8), At(1, 11));
    }

    [Fact]
    public void ARunOfSensorRecordsMinutesApartIsOneSensorHoweverLongItRuns()
    {
        var run = Enumerable.Range(0, 16).Select(i => Event(At(1, 8, 10 * i), DeviceEventType.SensorStart));

        DeviceChanges.Of(LegacyConsumableKind.Sensor, run).Should().Equal(At(1, 8));
    }

    [Fact]
    public void EachKindReadsOnlyTheEventsThatRenewIt()
    {
        DeviceEvent[] events =
        [
            Event(At(1, 8), DeviceEventType.SensorStart),
            Event(At(2, 8), DeviceEventType.CannulaChange),
            Event(At(3, 8), DeviceEventType.ReservoirChange),
            Event(At(4, 8), DeviceEventType.PumpBatteryChange),
            Event(At(5, 8), DeviceEventType.TransmitterSensorInsert),
        ];

        DeviceChanges.Of(LegacyConsumableKind.Sensor, events).Should().Equal(At(1, 8));
        DeviceChanges.Of(LegacyConsumableKind.Site, events).Should().Equal(At(2, 8));
        DeviceChanges.Of(LegacyConsumableKind.Reservoir, events).Should().Equal(At(3, 8));
        DeviceChanges.Of(LegacyConsumableKind.PumpBattery, events).Should().Equal(At(4, 8));
    }

    [Fact]
    public void TheAverageIsOverElapsedDaysAndSaysHowManyIntervalsItRestsOn()
    {
        var interval = DeviceChanges.AverageInterval([At(0, 0), At(2, 12), At(6, 12)]);

        interval.AverageDays.Should().BeApproximately(3.25, 1e-9);
        interval.Count.Should().Be(2);
    }

    [Fact]
    public void FewerThanTwoChangesHaveNoAverage()
    {
        DeviceChanges.AverageInterval([]).Should().Be(new ChangeInterval(null, 0));
        DeviceChanges.AverageInterval([At(1, 8)]).Should().Be(new ChangeInterval(null, 0));
    }

    private static long[] Days(params int[] days) => [.. days.Select(d => At(d, 0))];

    /// <summary>One pod change on day 5, a break, and a site change every 3 days from day 60 to 90.</summary>
    private static readonly DeviceEvent[] SitesAfterABreak =
    [
        Event(At(5, 0), DeviceEventType.PodChange),
        .. Enumerable.Range(0, 11).Select(i => Event(At(60 + 3 * i, 0), DeviceEventType.SiteChange)),
    ];

    [Fact]
    public void ABreakBetweenTwoKindsOfSiteChangeIsAPause()
    {
        var changes = DeviceChanges.Of(LegacyConsumableKind.Site, SitesAfterABreak);

        DeviceChanges.AverageIntervalWithoutPauses(changes).Should().Be(new ChangeInterval(3, 10));
    }

    [Fact]
    public void ABreakBetweenTwoKindsOfSensorRecordIsAPause()
    {
        var changes = DeviceChanges.Of(LegacyConsumableKind.Sensor,
        [
            Event(At(5, 0), DeviceEventType.SensorChange),
            .. new[] { 60, 70, 80, 90 }.Select(day => Event(At(day, 0), DeviceEventType.SensorStart)),
        ]);

        DeviceChanges.AverageIntervalWithoutPauses(changes).Should().Be(new ChangeInterval(10, 3));
    }

    [Fact]
    public void TheSiteChangeReportKeepsAPauseInItsAverage()
    {
        var report = new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact([], SitesAfterABreak);

        report.AverageDaysBetweenChanges.Should().Be(7.7);
    }

    [Fact]
    public void AGapOfTwiceTheMedianCountsAndALongerOneDoesNot()
    {
        DeviceChanges.AverageIntervalWithoutPauses(Days(0, 3, 6, 9, 15)).Should().Be(new ChangeInterval(3.75, 4));
        DeviceChanges.AverageIntervalWithoutPauses(Days(0, 3, 6, 9, 16)).Should().Be(new ChangeInterval(3, 3));
    }

    [Fact]
    public void AShortGapAlwaysCounts() =>
        DeviceChanges.AverageIntervalWithoutPauses([At(0, 0), At(4, 0), At(8, 0), At(8, 12), At(12, 12)])
            .Should().Be(new ChangeInterval(3.125, 4));

    [Fact]
    public void OneOrdinaryGapShowsAPause() =>
        DeviceChanges.AverageIntervalWithoutPauses(Days(5, 84, 87)).Should().Be(new ChangeInterval(3, 1));

    [Fact]
    public void TwoGapsOfWhichOneIsTwiceTheOtherBothCount() =>
        DeviceChanges.AverageIntervalWithoutPauses(Days(0, 7, 21)).Should().Be(new ChangeInterval(10.5, 2));

    [Fact]
    public void AHalfOfLongGapsIsLeftOut() =>
        DeviceChanges.AverageIntervalWithoutPauses(Days(0, 30, 33, 63, 66)).Should().Be(new ChangeInterval(3, 2));

    [Fact]
    public void RegularChangesHaveTheSameAverageWithAndWithoutPauses()
    {
        var changes = Days(0, 3, 6, 10, 12, 15);

        DeviceChanges.AverageIntervalWithoutPauses(changes).Should().Be(DeviceChanges.AverageInterval(changes));
    }

    [Fact]
    public void FewerThanTwoChangesHaveNoAverageWithoutPausesEither()
    {
        DeviceChanges.AverageIntervalWithoutPauses([]).Should().Be(new ChangeInterval(null, 0));
        DeviceChanges.AverageIntervalWithoutPauses(Days(1)).Should().Be(new ChangeInterval(null, 0));
    }

    [Fact]
    public void WrappedAndTheSiteChangeReportCountOneHistoryAsTheyDidApart()
    {
        DeviceEvent[] events =
        [
            Event(At(1, 8), DeviceEventType.SensorChange),
            Event(At(1, 9, 30), DeviceEventType.SensorStart),
            Event(At(1, 11), DeviceEventType.SensorStart),
            Event(At(11, 8), DeviceEventType.SensorStart),
            Event(At(2, 8), DeviceEventType.PodChange),
            Event(At(2, 9, 30), DeviceEventType.PodActivated),
            Event(At(2, 11), DeviceEventType.SiteChange),
            Event(At(2, 16), DeviceEventType.CannulaChange),
            Event(At(6, 8), DeviceEventType.SiteChange),
            Event(At(9, 8), DeviceEventType.SiteChange),
        ];

        WrappedKit.Calculate(events, At(0, 0), At(30, 0)).Should().Be(new WrappedKitResult(3, 4));

        var report = new StatisticsService(TimeProvider.System).CalculateSiteChangeImpact([], events);
        report.SiteChangeCount.Should().Be(4);
        report.AverageDaysBetweenChanges.Should().Be(2.3);
    }

    [Fact]
    public void EveryFigureCountsTheSameSensorsInOneMixedHistory()
    {
        var (inserted, replaced) = (At(1, 8), At(11, 8));
        DeviceEvent[] events =
        [
            Event(inserted, DeviceEventType.SensorChange),
            Event(At(1, 9, 30), DeviceEventType.SensorStart),
            Event(At(1, 9, 35), DeviceEventType.SensorStart),
            Event(At(5, 8), DeviceEventType.TransmitterSensorInsert),
            Event(replaced, DeviceEventType.SensorChange),
        ];
        var (from, to) = (At(0, 0), At(14, 0));
        var statistics = new StatisticsService(TimeProvider.System);

        var changes = DeviceChanges.Of(LegacyConsumableKind.Sensor, events);
        changes.Should().Equal(inserted, replaced);
        DeviceChanges.AverageInterval(changes).Should().Be(new ChangeInterval(10, 1));
        WrappedKit.Calculate(events, from, to).Should().Be(new WrappedKitResult(2, 0));

        statistics.AnalyzeGlucoseData(
                Flat(from, to, 120).Select(g => new SensorGlucose { Mgdl = g.Mgdl, Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(g.Mills).UtcDateTime }),
                [], [], windowDays: 14, population: TargetGroups.Default, deviceEvents: events)
            .DataQuality.SensorWarmups.Should().Be(2);

        var inputs = new EventResponseInputs
        {
            Series = new DailyProfileInputs
            {
                Zone = TimeZoneInfo.Utc,
                Insulin = new NetInsulinAboveSchedule([], [], []),
                Glucose = [.. Flat(from, to, 120)],
                Carbs = [],
                IobCob = [],
            },
            DeviceEvents = events,
        };
        var response = EventResponseCalculator.Calculate(
            inputs,
            LoopAnalysisMask.Build(new LoopAnalysisMasks(), from, to, TimeZoneInfo.Utc, inputs.Sources),
            from,
            to,
            new EventResponseDefinition { Cohorts = [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.SensorStart }] });
        response.Events.Select(e => new DateTimeOffset(e.At).ToUnixTimeMilliseconds()).Should().Equal(inserted, replaced);
    }

    [Fact]
    public void OneSiteChangeLeavesTheReportWithoutAnAverage()
    {
        var report = new StatisticsService(TimeProvider.System)
            .CalculateSiteChangeImpact([], [Event(At(1, 8), DeviceEventType.SiteChange)]);

        report.SiteChangeCount.Should().Be(1);
        report.AverageDaysBetweenChanges.Should().BeNull();
    }
}
