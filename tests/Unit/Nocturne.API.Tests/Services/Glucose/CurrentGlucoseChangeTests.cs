using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Glucose;

[Trait("Category", "Unit")]
public class CurrentGlucoseChangeTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    private static SensorGlucose Reading(
        double minutesAgo, double mgdl, string? source = "xdrip", string? device = "phone") => new()
        {
            Id = Guid.NewGuid(),
            Mgdl = mgdl,
            Timestamp = Now.AddMinutes(-minutesAgo),
            DataSource = source,
            Device = device,
        };

    private static Task<double?> ChangeOf(SensorGlucose latest, params SensorGlucose[] earlier)
    {
        var canonical = new Mock<ICanonicalGlucoseService>();
        canonical.Setup(c => c.GetStreamSeriesAsync(latest, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorGlucose _, DateTime since, CancellationToken _) => earlier
                .Append(latest)
                .Where(r => r.Timestamp >= since)
                .Select(r => (r, (Guid?)null))
                .ToList());
        return CurrentGlucoseChange.ForAsync(latest, canonical.Object, NullLogger.Instance, CancellationToken.None);
    }

    [Theory]
    [InlineData(5, 113, 7.0)]
    [InlineData(5, 120, 0.0)]
    [InlineData(10, 140, -10.0)]
    public async Task IsTheChangeOverFiveMinutesSinceTheReadingBefore(int minutesBefore, double mgdl, double expected)
    {
        (await ChangeOf(Reading(0, 120), Reading(minutesBefore, mgdl))).Should().Be(expected);
    }

    [Fact]
    public async Task IsUnknown_AcrossAGapLongerThanFifteenMinutes()
    {
        (await ChangeOf(Reading(0, 120), Reading(16, 200))).Should().BeNull();
    }

    [Fact]
    public async Task IsUnknown_ForAFirstReading()
    {
        (await ChangeOf(Reading(0, 120))).Should().BeNull();
    }

    [Theory]
    [InlineData("dexcom", "phone")]
    [InlineData("xdrip", "receiver")]
    public async Task DoesNotCompareAReadingOfAnotherUploaderOrStream(string source, string device)
    {
        var other = Reading(4, 200, source, device);

        (await ChangeOf(Reading(0, 120), other)).Should().BeNull();
        (await ChangeOf(Reading(0, 120), other, Reading(5, 113))).Should().Be(7);
    }

    [Fact]
    public async Task OfAOneMinuteSensor_IsTheChangeBetweenFiveMinuteBuckets()
    {
        var earlier = Enumerable.Range(1, 7).Select(i => Reading(i, 120 + 3 * i)).ToArray();

        // Mean of 120, 123, 126 against mean of 129, 132, 135, 138, 141.
        (await ChangeOf(Reading(0, 120), earlier)).Should().Be(-12);
    }

    [Fact]
    public async Task IgnoresTheDeltaTheReadingCarries()
    {
        var latest = Reading(0, 120);
        latest.Delta = 40;

        (await ChangeOf(latest, Reading(5, 113))).Should().Be(7);
        (await ChangeOf(latest)).Should().BeNull();
    }

    [Fact]
    public async Task IsUnknown_WhenTheReadingIsAnErrorCode()
    {
        (await ChangeOf(Reading(0, 10), Reading(1, 160), Reading(6, 150))).Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task IsUnknown_WhenAReadingItIsTakenBetweenWasPastTheSensorsRange(int minutesAgo)
    {
        SensorGlucose[] readings = [Reading(0, 401), Reading(1, 401), Reading(5, 401), Reading(6, 401)];
        readings.Single(r => r.Timestamp == Now.AddMinutes(-minutesAgo)).OutsideSensorRange = SensorRangeSide.Above;

        (await ChangeOf(readings[0], readings[1..])).Should().BeNull();
    }

    [Fact]
    public async Task IsUnknown_AcrossALow_WhoseStandInReadsAsAnErrorCode()
    {
        var low = Reading(5, 39);
        low.OutsideSensorRange = SensorRangeSide.Below;

        (await ChangeOf(Reading(0, 50), low, Reading(10, 60))).Should().BeNull();
    }

    [Fact]
    public async Task IsKnown_WhenOnlyAnOlderReadingWasPastTheSensorsRange()
    {
        var older = Reading(12, 401);
        older.OutsideSensorRange = SensorRangeSide.Above;

        (await ChangeOf(Reading(0, 360), Reading(5, 380), older)).Should().Be(-20);
    }

    [Fact]
    public async Task IsUnknown_WhenTheStreamCannotBeRead()
    {
        (await Failing(new InvalidOperationException("refused"))()).Should().BeNull();
    }

    [Fact]
    public async Task ACancelledReadThrows()
    {
        await Failing(new OperationCanceledException()).Should().ThrowAsync<OperationCanceledException>();
    }

    private static Func<Task<double?>> Failing(Exception failure)
    {
        var canonical = new Mock<ICanonicalGlucoseService>();
        canonical.Setup(c => c.GetStreamSeriesAsync(
                It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        return () => CurrentGlucoseChange.ForAsync(
            Reading(0, 120), canonical.Object, NullLogger.Instance, CancellationToken.None);
    }
}
