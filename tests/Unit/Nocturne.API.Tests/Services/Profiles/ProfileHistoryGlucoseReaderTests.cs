using FluentAssertions;
using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// Where <see cref="ProfileHistoryGlucoseReader.GetTraceAsync"/> breaks the line through its buckets, and
/// the shortest gap it says it breaks at.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileHistoryGlucoseReaderTests
{
    private const long Minute = 60_000;
    private const long From = 1_705_276_800_000;

    private readonly Mock<ISensorGlucoseRepository> _repository = new();

    /// <summary>
    /// The minute from the window's start and the mark of each bucket, for readings at
    /// <paramref name="minutes"/> in <paramref name="buckets"/> buckets of <paramref name="width"/> minutes.
    /// </summary>
    private async Task<List<(double Minute, bool StartsRun)>> TraceAsync(int width, int buckets, params double[] minutes)
    {
        var trace = await ReadAsync((long)width * buckets * Minute, buckets, minutes);
        return [.. trace.Points.Select(p => ((p.Mills - From) / (double)Minute, p.StartsRun))];
    }

    private Task<GlucoseTrace> ReadAsync(long length, int buckets, double[] minutes)
    {
        _repository
            .Setup(r => r.GetForAnalyticsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), GlucoseStreams.Canonical))
            .ReturnsAsync(minutes.Select(m => new SensorGlucose
            {
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From + (long)(m * Minute)).UtcDateTime,
                Mgdl = 100,
            }));

        return new ProfileHistoryGlucoseReader(_repository.Object, Mock.Of<IStatisticsService>())
            .GetTraceAsync(From, From + length, buckets, CancellationToken.None);
    }

    /// <summary>The shortest gap named for a window of <paramref name="days"/> days, which the page reads in 480 buckets.</summary>
    private async Task<int?> ShortestGapAsync(double days, double[] minutes, int buckets = 480) =>
        (await ReadAsync((long)(days * TimeSpan.MillisecondsPerDay), buckets, minutes)).ShortestGapMinutes;

    private static double[] Every5(double from, double to) =>
        [.. Enumerable.Range(0, (int)((to - from) / 5) + 1).Select(i => from + i * 5)];

    [Fact]
    public async Task EmptyBucketsBetweenReadingsAtTheirCadenceStartNoRun()
    {
        var trace = await TraceAsync(3, 20, Every5(0, 55));

        trace.Should().HaveCount(12).And.OnlyContain(p => !p.StartsRun);
    }

    [Theory]
    [InlineData(35, false)]
    [InlineData(35.1, true)]
    public async Task AGapStartsARunOnlyPastTheRuleOfTheReadings(double next, bool startsRun)
    {
        var trace = await TraceAsync(3, 20, [.. Every5(0, 20), next, next + 5, next + 10]);

        trace.Select(p => p.StartsRun).Should().Equal(false, false, false, false, false, startsRun, false, false);
    }

    [Theory]
    [InlineData(79.9, false)]
    [InlineData(80, true)]
    public async Task AGapShorterThanABucketStartsNoRun(double next, bool startsRun)
    {
        // Buckets of 60 minutes: both gaps are past the rule and cross the edge at 60.
        var trace = await TraceAsync(60, 3, [.. Every5(0, 20), next, next + 5, next + 10]);

        trace.Should().Equal((30, false), (90, startsRun));
    }

    [Fact]
    public async Task AGapInsideABucketThatHasOtherReadingsStartsNoRun()
    {
        var trace = await TraceAsync(120, 3, [.. Every5(0, 20), .. Every5(85, 235)]);

        trace.Should().Equal((60, false), (180, false));
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(5, null)]
    [InlineData(5.1, 16)]
    [InlineData(7, 21)]
    [InlineData(14, 42)]
    [InlineData(20, 60)]
    [InlineData(90, 5 * 60)]
    [InlineData(365, 19 * 60)]
    public async Task TheShortestGapIsABucketRoundedUp_WhereABucketIsLongerThanTheRuleOfTheReadings(
        double days, int? expected)
    {
        (await ShortestGapAsync(days, Every5(0, 60))).Should().Be(expected);
    }

    [Theory]
    [InlineData(23.5, 24 * 60)]
    [InlineData(24, 24 * 60)]
    [InlineData(25, 2 * 24 * 60)]
    public async Task TheShortestGapIsInWholeDaysFromADay(double bucketHours, int expected)
    {
        (await ShortestGapAsync(bucketHours * 10 / 24, Every5(0, 60), buckets: 10)).Should().Be(expected);
    }

    [Fact]
    public async Task TheShortestGapIsNamedWhereOnlyAnEarlierSensorHasGapsShorterThanABucket()
    {
        double[] oneMinuteThenFive = [.. Enumerable.Range(0, 30).Select(i => (double)i), .. Every5(34, 134)];

        (await ShortestGapAsync(3, Every5(0, 134))).Should().BeNull();
        (await ShortestGapAsync(3, oneMinuteThenFive)).Should().Be(9);
    }

    [Fact]
    public async Task TheShortestGapFollowsTheWindowWhereTheReaderSeesOnlyItsLastDay()
    {
        const double lastDay = 89 * 24 * 60;

        (await ShortestGapAsync(90, Every5(lastDay, lastDay + 600))).Should().Be(5 * 60);
    }

    [Fact]
    public async Task AWindowWithoutReadingsNamesNoShortestGap()
    {
        var trace = await ReadAsync(90 * TimeSpan.MillisecondsPerDay, 480, []);

        trace.Points.Should().BeEmpty();
        trace.ShortestGapMinutes.Should().BeNull();
    }

    [Fact]
    public async Task TheFirstBucketStartsNoRunHoweverLateItIs_AndTheReadStaysInTheWindow()
    {
        var trace = await TraceAsync(3, 60, Every5(120, 150));

        trace.Should().OnlyContain(p => !p.StartsRun);
        _repository.Verify(
            r => r.GetForAnalyticsAsync(
                DateTimeOffset.FromUnixTimeMilliseconds(From).UtcDateTime, It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(),
                It.IsAny<GlucoseStreams>()),
            Times.Once);
        _repository.VerifyNoOtherCalls();
    }
}
