using FluentAssertions;
using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>Where <see cref="ProfileHistoryGlucoseReader.GetTraceAsync"/> breaks the line through its buckets.</summary>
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

        var trace = await new ProfileHistoryGlucoseReader(_repository.Object, Mock.Of<IStatisticsService>())
            .GetTraceAsync(From, From + (long)width * buckets * Minute, buckets, CancellationToken.None);
        return [.. trace.Select(p => ((p.Mills - From) / (double)Minute, p.StartsRun))];
    }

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
