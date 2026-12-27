using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ChartData;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.ChartData;

public class BasalSeriesBuilderTests
{
    // Common test timestamp: 2023-11-15T00:00:00Z in millis
    private const long TestMills = 1700000000000L;

    private static Mock<IBasalSegmentService> ScheduleOf(params (long Start, long End, double Rate)[] segments)
    {
        var service = new Mock<IBasalSegmentService>();
        service
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) => segments
                .Where(g => g.End > from && g.Start < to)
                .Select(g => new BasalSegment(Math.Max(g.Start, from), Math.Min(g.End, to), g.Rate, g.Rate, "Default"))
                .ToAsyncEnumerable());
        return service;
    }

    private static Mock<IBasalSegmentService> FlatSchedule(double rate) =>
        ScheduleOf((long.MinValue, long.MaxValue, rate));

    [Fact]
    public async Task BuildAsync_FillsFromTheSegmentSource()
    {
        var startTime = TestMills;
        var endTime = TestMills + 30 * 60 * 1000;
        var builder = new BasalSeriesBuilder(
            FlatSchedule(1.7).Object, NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync(tempBasals: [], startTime, endTime, [], null, CancellationToken.None);

        result.Should().NotBeEmpty();
        result.Should().AllSatisfy(p => p.Rate.Should().BeApproximately(1.7, 0.001));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(59, true)]
    [InlineData(60, false)]
    [InlineData(null, false)]
    public async Task BuildAsync_MarksTheRateOfARecordShorterThanAMinute(int? seconds, bool momentary)
    {
        var temp = new TempBasal
        {
            StartTimestamp = (TestMills + 60_000).ToUtcDateTime(),
            EndTimestamp = seconds is { } length ? (TestMills + 60_000 + length * 1000).ToUtcDateTime() : null,
            Rate = 1080,
        };
        var builder = new BasalSeriesBuilder(FlatSchedule(1.0).Object, NullLogger<BasalSeriesBuilder>.Instance);
        var clipped = StatisticsService.ClipOverlappingTempBasals([temp], PumpSuspensions.None, TestMills + 80_000);

        var result = await builder.BuildAsync(clipped, TestMills, TestMills + 600_000, [], null, CancellationToken.None);

        result.Single(p => p.Rate == 1080).IsMomentary.Should().Be(momentary);
        result.Where(p => p.Rate != 1080).Should().OnlyContain(p => !p.IsMomentary);
    }

    [Fact]
    public async Task BuildAsync_DrawsAStepOfOneHundredthOfAUnit()
    {
        const long hour = 60 * 60 * 1000;
        var builder = new BasalSeriesBuilder(
            ScheduleOf((TestMills, TestMills + hour, 0.8), (TestMills + hour, TestMills + 2 * hour, 0.81)).Object,
            NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync(tempBasals: [], TestMills, TestMills + 2 * hour, [], null, CancellationToken.None);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((TestMills, 0.8), (TestMills + hour, 0.81));
    }

    [Fact]
    public async Task BuildAsync_AnUnknownTempThatRunsPastTheWindow_AddsNothingAtItsEnd()
    {
        const long hour = 60 * 60 * 1000;
        var unknown = new TempBasal
        {
            StartTimestamp = (TestMills + hour).ToUtcDateTime(),
            EndTimestamp = (TestMills + 3 * hour).ToUtcDateTime(),
            Rate = null,
        };

        var result = await new BasalSeriesBuilder(FlatSchedule(1.0).Object, NullLogger<BasalSeriesBuilder>.Instance)
            .BuildAsync([unknown], TestMills, TestMills + 2 * hour, [], null, CancellationToken.None);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((TestMills, 1.0), (TestMills + hour, 1.0));
    }

    [Fact]
    public async Task BuildAsync_RowStartedBeforeWindow_IsClippedToWindowStart()
    {
        var startTime = TestMills;
        var endTime = TestMills + 60 * 60 * 1000;
        var tempBasal = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startTime - 20 * 60 * 1000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startTime + 10 * 60 * 1000).UtcDateTime,
            Rate = 0.4,
            Origin = TempBasalOrigin.Algorithm,
        };
        var builder = new BasalSeriesBuilder(FlatSchedule(1.2).Object, NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync([tempBasal], startTime, endTime, [], null, CancellationToken.None);

        result[0].Timestamp.Should().Be(startTime);
        result[0].Rate.Should().BeApproximately(0.4, 0.001);
        result[1].Timestamp.Should().Be(startTime + 10 * 60 * 1000);
        result[1].Rate.Should().BeApproximately(1.2, 0.001);
    }

    [Fact]
    public async Task BuildAsync_RelativeTempOfUnknownRate_CancelsThePreviousTempAndShowsTheSchedule()
    {
        var startTime = TestMills;
        var endTime = TestMills + 60 * 60 * 1000;
        TempBasal Temp(int fromMinutes, int toMinutes, double? rate, double? percent) => new()
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startTime + fromMinutes * 60_000L).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startTime + toMinutes * 60_000L).UtcDateTime,
            Rate = rate,
            Percent = percent,
            Origin = TempBasalOrigin.Manual,
        };
        var builder = new BasalSeriesBuilder(FlatSchedule(1.2).Object, NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync(
            [Temp(0, 30, 0.4, null), Temp(10, 40, null, -50)], startTime, endTime, [], null, CancellationToken.None);

        result[0].Timestamp.Should().Be(startTime);
        result[0].Rate.Should().BeApproximately(0.4, 0.001);
        result[1].Timestamp.Should().Be(startTime + 10 * 60_000L);
        result[1].Rate.Should().BeApproximately(1.2, 0.001);
        result[1].Origin.Should().Be(BasalDeliveryOrigin.Inferred);
        result.Should().NotContain(p => p.Timestamp > startTime && p.Rate < 1.2 - 0.001);
    }

    /// <summary>The loop's zero temp runs under an extended bolus of 1 U/h, so all the pump gives is the bolus.</summary>
    [Fact]
    public async Task BuildAsync_AnExtendedBolusBesideATempBasal_IsDrawnAtItsOwnRate()
    {
        var start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var startTime = start.ToMills();
        var both = new TempBasal
        {
            StartTimestamp = start, EndTimestamp = start.AddMinutes(30), Rate = 1, ScheduledRate = 0.8, ExtendedBolusRate = 1,
            Origin = TempBasalOrigin.ExtendedBolus,
        };
        var builder = new BasalSeriesBuilder(FlatSchedule(0.8).Object, NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync([both], startTime, startTime + 30 * 60_000L, [], null, CancellationToken.None);

        var point = result.Should().ContainSingle().Subject;
        (point.Rate, point.ExtendedBolusRate, point.Origin).Should().Be((1, 1, BasalDeliveryOrigin.ExtendedBolus));
    }

    /// <summary>
    /// Injection (MDI) therapy produces no TempBasal records and often no therapy
    /// profile either. A flat band would draw like pump-confirmed delivery, inventing
    /// basal the wearer never received. With no schedule the whole window is one gap.
    /// </summary>
    [Fact]
    public async Task BuildAsync_WithNoSchedule_IsOneGapRatherThanAFlatDefault()
    {
        var startTime = TestMills;
        var endTime = TestMills + 6 * 60 * 60 * 1000;

        var builder = new BasalSeriesBuilder(ScheduleOf().Object, NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync(tempBasals: [], startTime, endTime, [], null, CancellationToken.None);

        result.Select(Drawn).Should().Equal(Gap(startTime));
    }

    private static (long, double?, double?, BasalDeliveryOrigin) Drawn(BasalPoint p) => (p.Timestamp, p.Rate, p.ScheduledRate, p.Origin);

    private static (long, double?, double?, BasalDeliveryOrigin) Gap(long at) => (at, null, null, BasalDeliveryOrigin.Unknown);

    [Fact]
    public async Task BuildAsync_TimeNoScheduleCovers_IsAGapUpToTheNextRate()
    {
        var start = TestMills;
        var schedule = ScheduleOf((start, start + 20 * Minute, 1.0), (start + 50 * Minute, start + 55 * Minute, 1.0));

        var result = await BuildGapAsync(
            schedule, start, start + 60 * Minute, Temp(start + 30 * Minute, start + 40 * Minute, 2.0));

        result.Select(Drawn).Should().Equal(
            (start, 1.0, 1.0, BasalDeliveryOrigin.Inferred),
            Gap(start + 20 * Minute),
            (start + 30 * Minute, 2.0, null, BasalDeliveryOrigin.Algorithm),
            Gap(start + 40 * Minute),
            (start + 50 * Minute, 1.0, 1.0, BasalDeliveryOrigin.Inferred),
            Gap(start + 55 * Minute));
        result[1].FillColor.Should().Be(ChartColor.InsulinBasalUnknown);
        result[1].StrokeColor.Should().Be(ChartColor.InsulinBasalUnknown);
    }

    [Fact]
    public async Task BuildAsync_AScheduleThatStartsInTheWindow_LeavesAGapBeforeIt()
    {
        var start = TestMills;

        var result = await BuildGapAsync(
            ScheduleOf((start + 20 * Minute, start + 60 * Minute, 1.0)), start, start + 60 * Minute);

        result.Select(Drawn).Should().Equal(
            Gap(start), (start + 20 * Minute, 1.0, 1.0, BasalDeliveryOrigin.Inferred));
    }

    [Fact]
    public async Task BuildAsync_AGapBetweenStretchesOfOneRate_IsStillMarked()
    {
        var start = TestMills;
        var schedule = ScheduleOf((start, start + 20 * Minute, 1.0), (start + 40 * Minute, start + 60 * Minute, 1.0));

        var result = await BuildGapAsync(schedule, start, start + 60 * Minute);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal(
            (start, 1.0), (start + 20 * Minute, null), (start + 40 * Minute, 1.0));
    }

    [Fact]
    public async Task BuildAsync_APercentTempOfUnknownRateWithNoSchedule_IsPartOfOneGap()
    {
        var start = TestMills;

        var result = await BuildGapAsync(
            ScheduleOf((start, start + 10 * Minute, 1.0)), start, start + 60 * Minute,
            Temp(start + 20 * Minute, start + 40 * Minute, rate: null));

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((start, 1.0), (start + 10 * Minute, null));
    }

    private const long Edge = TestMills;
    private const long Hour = 60 * 60 * 1000;

    private static Task<List<BasalPoint>> BuildForAsync(long? visibleFrom, long start, long end, params TempBasal[] temps) =>
        new BasalSeriesBuilder(
            ScheduleOf((Edge - 48 * Hour, Edge + 6 * Hour, 1.5), (Edge + 6 * Hour, Edge + 14 * Hour, 1.0), (Edge + 14 * Hour, long.MaxValue, 2.0)).Object,
            NullLogger<BasalSeriesBuilder>.Instance)
        .BuildAsync([.. temps], start, end, [], visibleFrom, CancellationToken.None);

    /// <summary>The rate a step series gives at <paramref name="mills"/>.</summary>
    private static double? RateAt(List<BasalPoint> series, long mills) => series.Last(p => p.Timestamp <= mills).Rate;

    [Fact]
    public async Task BuildAsync_ForAClampedReader_GivesOnlyTheScheduledRateUntilTwelveHoursAfterTheEdge()
    {
        var result = await BuildForAsync(Edge, Edge - 72 * Hour, Edge + 24 * Hour);

        result.Select(Drawn).Should().Equal(
            Gap(Edge - 72 * Hour),
            (Edge - 48 * Hour, null, 1.5, BasalDeliveryOrigin.Unknown),
            (Edge + 6 * Hour, null, 1.0, BasalDeliveryOrigin.Unknown),
            (Edge + 12 * Hour, 1.0, 1.0, BasalDeliveryOrigin.Inferred),
            (Edge + 14 * Hour, 2.0, 2.0, BasalDeliveryOrigin.Inferred));
    }

    [Fact]
    public async Task BuildAsync_ForAClampedReader_WithAWindowThatEndsWithTheWait_HasNoDeliveredRate() =>
        (await BuildForAsync(Edge, Edge + 7 * Hour, Edge + 12 * Hour)).Select(Drawn).Should().Equal(
            (Edge + 7 * Hour, null, 1.0, BasalDeliveryOrigin.Unknown));

    [Fact]
    public async Task BuildAsync_ForAClampedReader_KeepsTheVisibleTempsAndNoDeliveredRateBetweenThem()
    {
        var result = await BuildForAsync(Edge, Edge, Edge + 13 * Hour,
            Temp(Edge + Hour, Edge + 2 * Hour, 0.4), Temp(Edge + 3 * Hour, Edge + 4 * Hour, rate: null), Temp(Edge + 11 * Hour, Edge + 12 * Hour + 1, 0.6));

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal(
            (Edge, null), (Edge + Hour, 0.4), (Edge + 2 * Hour, null), (Edge + 3 * Hour, null),
            (Edge + 4 * Hour, null), (Edge + 6 * Hour, null), (Edge + 11 * Hour, 0.6), (Edge + 12 * Hour + 1, 1.0));
        result.Select(p => p.ScheduledRate).Should().Equal(1.5, 1.5, 1.5, 1.5, 1.5, 1.0, 1.0, 1.0);
    }

    [Fact]
    public async Task BuildAsync_ForAClampedReader_GivesTheOwnersRateOrNone()
    {
        var hidden = Temp(Edge - Minute, Edge + 12 * Hour - Minute, 3.0);
        var shown = Temp(Edge + 13 * Hour, Edge + 14 * Hour, 0.5);

        var owner = await BuildForAsync(null, Edge, Edge + 24 * Hour, hidden, shown);
        var clamped = await BuildForAsync(Edge, Edge, Edge + 24 * Hour, shown);

        for (var at = Edge; at < Edge + 24 * Hour; at += 5 * Minute)
        {
            if (RateAt(clamped, at) is { } rate)
                rate.Should().Be(RateAt(owner, at), $"{(at - Edge) / Minute} minutes after the edge");
        }
        RateAt(clamped, Edge + 12 * Hour).Should().Be(1.0);
    }

    [Fact]
    public async Task BuildAsync_AScheduleEndingAsATempEnds_IsNotDrawnPastIt()
    {
        var startTime = TestMills;
        var builder = new BasalSeriesBuilder(
            ScheduleOf((startTime, startTime + 30 * Minute, 1.0)).Object, NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync(
            [Temp(startTime + 20 * Minute, startTime + 30 * Minute, 2.0)], startTime, startTime + 60 * Minute, [], null, CancellationToken.None);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal(
            (startTime, 1.0), (startTime + 20 * Minute, 2.0), (startTime + 30 * Minute, null));
    }

    [Fact]
    public async Task BuildAsync_AScheduleChangingAsATempStarts_IsDrawnOnlyAfterTheTemp()
    {
        var startTime = TestMills;
        var builder = new BasalSeriesBuilder(
            ScheduleOf((startTime, startTime + 30 * Minute, 1.0), (startTime + 30 * Minute, startTime + 60 * Minute, 3.0)).Object,
            NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync(
            [Temp(startTime + 30 * Minute, startTime + 40 * Minute, 2.0)], startTime, startTime + 60 * Minute, [], null, CancellationToken.None);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal(
            (startTime, 1.0), (startTime + 30 * Minute, 2.0), (startTime + 40 * Minute, 3.0));
    }

    [Fact]
    public async Task BuildAsync_AZeroLengthTempOfUnknownRate_AddsNoPointOfItsOwn()
    {
        var startTime = TestMills;
        var builder = new BasalSeriesBuilder(FlatSchedule(1.0).Object, NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync(
            [Temp(startTime + 30 * Minute, startTime + 30 * Minute, rate: null)], startTime, startTime + 60 * Minute, [], null,
            CancellationToken.None);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((startTime, 1.0), (startTime + 30 * Minute, 1.0));
    }

    [Fact]
    public async Task BuildAsync_AScheduleChangeOfAThousandthOrLess_IsNotDrawn()
    {
        var startTime = TestMills;
        var builder = new BasalSeriesBuilder(
            ScheduleOf((startTime, startTime + 30 * Minute, 0.0), (startTime + 30 * Minute, startTime + 60 * Minute, 0.001)).Object,
            NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync([], startTime, startTime + 60 * Minute, [], null, CancellationToken.None);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((startTime, 0.0));
    }

    private static TempBasal Temp(long start, long end, double? rate) => new()
    {
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(end).UtcDateTime,
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
    };

    /// <summary>
    /// Real TempBasal records are pump-confirmed delivery and must still be drawn
    /// when there is no schedule; only the inferred fill is suppressed.
    /// </summary>
    [Fact]
    public async Task BuildAsync_WithNoSchedule_StillReturnsRecordedTempBasals()
    {
        var startTime = TestMills;
        var endTime = TestMills + 60 * 60 * 1000;

        // StartMills/EndMills are computed from the timestamps, so drive those.
        var tempBasal = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startTime + 10 * 60 * 1000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(startTime + 40 * 60 * 1000).UtcDateTime,
            Rate = 0.65,
            Origin = TempBasalOrigin.Algorithm,
        };

        var builder = new BasalSeriesBuilder(ScheduleOf().Object, NullLogger<BasalSeriesBuilder>.Instance);

        var result = await builder.BuildAsync(
            tempBasals: [tempBasal],
            startTime,
            endTime,
            overrides: [], null,
            CancellationToken.None);

        // No profile means no scheduled rate to compare against, not a placeholder one.
        result.Select(Drawn).Should().Equal(
            Gap(startTime),
            (startTime + 10 * Minute, 0.65, null, BasalDeliveryOrigin.Algorithm),
            Gap(startTime + 40 * Minute));
    }

    private const long Midnight = 1700006400000L;
    private const long Minute = 60_000L;
    private const long SixAm = Midnight + 6 * 60 * Minute;

    private static Task<List<BasalPoint>> BuildGapAsync(
        Mock<IBasalSegmentService> schedule, long startTime, long endTime, params TempBasal[] temps)
    {
        return BuildGapAsync(schedule, startTime, endTime, [], temps);
    }

    private static Task<List<BasalPoint>> BuildGapAsync(
        Mock<IBasalSegmentService> schedule, long startTime, long endTime,
        IReadOnlyList<ScaleFactorInterval> overrides, params TempBasal[] temps)
    {
        var builder = new BasalSeriesBuilder(
            schedule.Object, NullLogger<BasalSeriesBuilder>.Instance);
        return builder.BuildAsync(
            [.. temps], startTime, endTime, overrides, null, CancellationToken.None);
    }

    [Fact]
    public async Task BuildAsync_ScheduleChangeInsideAGap_StepsAtTheExactInstant()
    {
        var start = SixAm - 2 * Minute;
        var end = SixAm + 20 * Minute;
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));

        var result = await BuildGapAsync(schedule, start, end);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((start, 1.0), (SixAm, 2.0));
        result.Should().AllSatisfy(p => p.Origin.Should().Be(BasalDeliveryOrigin.Inferred));
    }

    [Fact]
    public async Task BuildAsync_ProfileSwitchInsideAGap_StepsAtTheSwitchInstant()
    {
        var start = SixAm - 7 * Minute;
        var switchAt = SixAm + 3 * Minute + 17_000;
        var end = SixAm + 30 * Minute;
        var schedule = new Mock<IBasalSegmentService>();
        schedule
            .Setup(s => s.GetSegmentsAsync(start, end, It.IsAny<CancellationToken>()))
            .Returns(new[]
            {
                new BasalSegment(start, switchAt, 0.8, 0.8, "Weekday"),
                new BasalSegment(switchAt, end, 1.4, 1.4, "Weekend"),
            }.ToAsyncEnumerable());

        var result = await BuildGapAsync(schedule, start, end);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((start, 0.8), (switchAt, 1.4));
    }

    [Fact]
    public async Task BuildAsync_PercentageChangeInsideAGap_StepsAtTheChangeInstant()
    {
        var start = SixAm;
        var changeAt = SixAm + 11 * Minute + 30_000;
        var end = SixAm + 40 * Minute;
        var schedule = new Mock<IBasalSegmentService>();
        schedule
            .Setup(s => s.GetSegmentsAsync(start, end, It.IsAny<CancellationToken>()))
            .Returns(new[]
            {
                new BasalSegment(start, changeAt, 1.0, 1.0, "Default"),
                new BasalSegment(changeAt, end, 1.5, 1.0, "Default"),
            }.ToAsyncEnumerable());

        var result = await BuildGapAsync(schedule, start, end);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((start, 1.0), (changeAt, 1.5));
    }

    [Fact]
    public async Task BuildAsync_GapWithNoBoundary_IsOnePoint()
    {
        var start = SixAm + Minute;
        var end = SixAm + 50 * Minute;
        var schedule = new Mock<IBasalSegmentService>();
        schedule
            .Setup(s => s.GetSegmentsAsync(start, end, It.IsAny<CancellationToken>()))
            .Returns(new[]
            {
                new BasalSegment(start, SixAm + 20 * Minute, 1.0, 1.0, "Default"),
                new BasalSegment(SixAm + 20 * Minute, end, 1.0, 1.0, "Default"),
            }.ToAsyncEnumerable());

        var result = await BuildGapAsync(schedule, start, end);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((start, 1.0));
    }

    [Fact]
    public async Task BuildAsync_GapBetweenTempBasals_StepsAtTheScheduleBoundary()
    {
        var start = SixAm - 20 * Minute;
        var end = SixAm + 40 * Minute;
        TempBasal Temp(long from, long to) => new()
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(to).UtcDateTime,
            Rate = 0.3,
            Origin = TempBasalOrigin.Algorithm,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));

        var result = await BuildGapAsync(
            schedule, start, end, Temp(start, SixAm - 8 * Minute), Temp(SixAm + 10 * Minute, end));

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal(
            (start, 0.3), (SixAm - 8 * Minute, 1.0), (SixAm, 2.0), (SixAm + 10 * Minute, 0.3));
    }

    [Fact]
    public async Task BuildAsync_SeveralGaps_FetchTheScheduleOnce()
    {
        var start = SixAm - 30 * Minute;
        var end = SixAm + 60 * Minute;
        TempBasal Temp(long from, long to) => new()
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(to).UtcDateTime,
            Rate = 0.3,
            Origin = TempBasalOrigin.Algorithm,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));

        var result = await BuildGapAsync(
            schedule, start, end,
            Temp(SixAm - 20 * Minute, SixAm - 10 * Minute),
            Temp(SixAm + 5 * Minute, SixAm + 15 * Minute),
            Temp(SixAm + 30 * Minute, SixAm + 40 * Minute));

        schedule.Verify(
            s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Once);
        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal(
            (start, 1.0),
            (SixAm - 20 * Minute, 0.3),
            (SixAm - 10 * Minute, 1.0),
            (SixAm, 2.0),
            (SixAm + 5 * Minute, 0.3),
            (SixAm + 15 * Minute, 2.0),
            (SixAm + 30 * Minute, 0.3),
            (SixAm + 40 * Minute, 2.0));
    }

    [Fact]
    public async Task BuildAsync_ZeroLengthRelativeTempOfUnknownRate_AddsNoPoint()
    {
        var start = SixAm - 20 * Minute;
        var end = SixAm + 40 * Minute;
        var at = end;
        var relative = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime,
            Percent = -50,
            Origin = TempBasalOrigin.Manual,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));

        var result = await BuildGapAsync(schedule, start, end, relative);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((start, 1.0), (SixAm, 2.0));
    }

    [Fact]
    public async Task BuildAsync_RecordedTempWithoutScheduledRate_TakesItFromTheCoveringSegment()
    {
        var start = SixAm - 20 * Minute;
        var end = SixAm + 40 * Minute;
        var temp = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SixAm + 5 * Minute).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SixAm + 15 * Minute).UtcDateTime,
            Rate = 0.3,
            Origin = TempBasalOrigin.Algorithm,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));

        var result = await BuildGapAsync(schedule, start, end, temp);

        result.Single(p => p.Origin == BasalDeliveryOrigin.Algorithm).ScheduledRate.Should().Be(2.0);
    }

    [Fact]
    public async Task BuildAsync_TempEndingBeforeItStarts_FillsFromTheScheduleAtItsEnd()
    {
        var start = SixAm - 20 * Minute;
        var end = SixAm + 30 * Minute;
        var inverted = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SixAm + 10 * Minute).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SixAm - 5 * Minute).UtcDateTime,
            Rate = 0.5,
            Origin = TempBasalOrigin.Algorithm,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));

        var result = await BuildGapAsync(schedule, start, end, inverted);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal(
            (start, 1.0),
            (SixAm, 2.0),
            (SixAm + 10 * Minute, 0.5),
            (SixAm - 5 * Minute, 1.0),
            (SixAm, 2.0));
    }

    [Fact]
    public async Task BuildAsync_GapStartingOnAScheduleBoundary_IsOnePointAtTheNewRate()
    {
        var start = SixAm - 20 * Minute;
        var end = SixAm + 20 * Minute;
        var temp = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SixAm).UtcDateTime,
            Rate = 0.3,
            Origin = TempBasalOrigin.Algorithm,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));

        var result = await BuildGapAsync(schedule, start, end, temp);

        result.Select(p => (p.Timestamp, p.Rate)).Should().Equal((start, 0.3), (SixAm, 2.0));
    }

    [Fact]
    public async Task BuildAsync_RecordedTempStartingOnAScheduleBoundary_TakesTheNewSegmentRate()
    {
        var start = SixAm - 20 * Minute;
        var end = SixAm + 40 * Minute;
        var temp = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SixAm).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(SixAm + 10 * Minute).UtcDateTime,
            Rate = 0.3,
            Origin = TempBasalOrigin.Algorithm,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));

        var result = await BuildGapAsync(schedule, start, end, temp);

        result.Single(p => p.Origin == BasalDeliveryOrigin.Algorithm).ScheduledRate.Should().Be(2.0);
    }

    [Fact]
    public async Task BuildAsync_OverrideInsideAGap_ScalesTheInferredDeliveryAndStepsAtItsEdges()
    {
        var start = SixAm - 20 * Minute;
        var end = SixAm + 20 * Minute;
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));
        ScaleFactorInterval[] overrides = [new(SixAm - 10 * Minute, SixAm + 10 * Minute, 0.5)];

        var result = await BuildGapAsync(schedule, start, end, overrides);

        result.Select(p => (p.Timestamp, p.Rate, p.ScheduledRate)).Should().Equal(
            (start, 1.0, 1.0),
            (SixAm - 10 * Minute, 0.5, 0.5),
            (SixAm, 1.0, 1.0),
            (SixAm + 10 * Minute, 2.0, 2.0));
    }

    [Fact]
    public async Task BuildAsync_RecordedTempWithoutScheduledRateDuringAnOverride_TakesTheScaledRate()
    {
        var start = SixAm + 5 * Minute;
        var end = SixAm + 30 * Minute;
        var temp = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start + 10 * Minute).UtcDateTime,
            Rate = 0.3,
            Origin = TempBasalOrigin.Algorithm,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));
        ScaleFactorInterval[] overrides = [new(SixAm, end, 1.5)];

        var result = await BuildGapAsync(schedule, start, end, overrides, temp);

        result.Single(p => p.Origin == BasalDeliveryOrigin.Algorithm).ScheduledRate.Should().Be(3.0);
    }

    [Fact]
    public async Task BuildAsync_DeviceScheduledRateDuringAnOverride_StillWins()
    {
        var start = SixAm + 5 * Minute;
        var end = SixAm + 30 * Minute;
        var temp = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start + 10 * Minute).UtcDateTime,
            Rate = 0.3,
            ScheduledRate = 2.4,
            Origin = TempBasalOrigin.Algorithm,
        };
        var schedule = ScheduleOf((Midnight, SixAm, 1.0), (SixAm, Midnight + 24 * 60 * Minute, 2.0));
        ScaleFactorInterval[] overrides = [new(SixAm, end, 1.5)];

        var result = await BuildGapAsync(schedule, start, end, overrides, temp);

        result.Single(p => p.Origin == BasalDeliveryOrigin.Algorithm).ScheduledRate.Should().Be(2.4);
    }
}
