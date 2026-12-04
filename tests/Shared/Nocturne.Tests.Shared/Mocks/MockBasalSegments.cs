using Moq;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.Tests.Shared.Mocks;

public static class MockBasalSegments
{
    /// <summary>A tenant with no basal schedule: no segment for any window.</summary>
    public static Mock<IBasalSegmentService> None()
    {
        var segments = new Mock<IBasalSegmentService>();
        segments
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerable.Empty<BasalSegment>());
        return segments;
    }

    /// <summary>A schedule of <paramref name="rate"/> U/h over whatever window it is asked for.</summary>
    public static Mock<IBasalSegmentService> Flat(double rate)
    {
        var segments = new Mock<IBasalSegmentService>();
        segments
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) =>
                new[] { new BasalSegment(from, to, rate, rate, "Default") }.ToAsyncEnumerable());
        return segments;
    }

    /// <summary>A schedule of <paramref name="entries"/> in UTC over whatever window it is asked for.</summary>
    public static Mock<IBasalSegmentService> Of(params ScheduleEntry[] entries)
    {
        var segments = new Mock<IBasalSegmentService>();
        segments
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) => Over(from, to, entries).ToAsyncEnumerable());
        return segments;
    }

    /// <summary>
    /// The segments of a schedule of <paramref name="entries"/> over <c>[from, to)</c>, as
    /// <see cref="BasalCalculator"/> builds them for <c>BasalSegmentService</c>.
    /// </summary>
    public static List<BasalSegment> Over(
        long from,
        long to,
        IEnumerable<ScheduleEntry> entries,
        double percentage = 100,
        long timeshiftMs = 0,
        string? timeZoneId = null) =>
        [.. BasalCalculator.BuildSegments(
            new BasalWindow(from, to),
            [new ScheduleAssignment(
                from,
                to,
                "Default",
                [.. entries
                    .Select(e => new ScheduleEntry { TimeAsSeconds = ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time), Value = e.Value })
                    .OrderBy(e => e.TimeAsSeconds)],
                percentage,
                timeshiftMs,
                timeZoneId)])];
}
