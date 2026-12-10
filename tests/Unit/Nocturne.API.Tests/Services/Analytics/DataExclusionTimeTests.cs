using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Analytics;

public class DataExclusionTimeTests
{
    private static readonly DateTime First = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task The_posted_readings_read_the_spans_from_their_first_to_their_last_reading()
    {
        var readings = new[] { Reading(First.AddMinutes(20)), Reading(First), Reading(First.AddMinutes(40)), Reading(First.AddMinutes(10)) };
        var spans = new Mock<IStateSpanRepository>();
        (DateTime From, DateTime To) asked = default;
        spans.Setup(s => s.GetDataExclusionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime from, DateTime to, CancellationToken _) => asked = (from, to))
            .ReturnsAsync(
            [
                new StateSpan { Category = StateSpanCategory.DataExclusion, StartTimestamp = First.AddMinutes(10), EndTimestamp = First.AddMinutes(20) },
                new StateSpan { Category = StateSpanCategory.DataExclusion, StartTimestamp = First.AddMinutes(40) },
            ]);

        var excluded = await DataExclusionTime.ReadAsync(spans.Object, readings, CancellationToken.None);

        asked.Should().Be((First, First.AddMinutes(40)));
        readings.Where(r => excluded.Contains(r.Mills)).Select(r => r.Timestamp)
            .Should().BeEquivalentTo([First.AddMinutes(10), First.AddMinutes(40)], "a span covers its start and not its end, and an open span runs on");
    }

    [Fact]
    public async Task No_posted_readings_read_no_spans()
    {
        var spans = new Mock<IStateSpanRepository>(MockBehavior.Strict);

        (await DataExclusionTime.ReadAsync(spans.Object, [], CancellationToken.None)).Should().Be(Nocturne.Core.Clinical.LoopAnalysis.IntervalSet.Empty);
    }

    [Fact]
    public async Task The_summary_clips_the_spans_to_the_period_and_counts_overlaps_once()
    {
        var spans = new Mock<IStateSpanRepository>();
        spans.Setup(s => s.GetDataExclusionsAsync(First, First.AddHours(4), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                Span(First.AddMinutes(-30), First.AddMinutes(30)),
                Span(First.AddMinutes(20), First.AddMinutes(60)),
                Span(First.AddMinutes(60), First.AddMinutes(90)),
                Span(First.AddHours(3)),
            ]);

        var summary = await DataExclusionTime.SummariseAsync(
            spans.Object, First.ToMills(), First.AddHours(4).ToMills(), CancellationToken.None);

        summary.Minutes.Should().Be(150, "the first 90 minutes, joined, and the last hour of the open span");
        summary.Periods.Should().Be(2);
    }

    [Fact]
    public async Task A_period_that_has_not_started_reads_no_spans()
    {
        var spans = new Mock<IStateSpanRepository>(MockBehavior.Strict);

        var summary = await DataExclusionTime.SummariseAsync(spans.Object, First.ToMills(), First.ToMills(), CancellationToken.None);

        summary.Minutes.Should().Be(0);
        summary.Periods.Should().Be(0);
    }

    private static StateSpan Span(DateTime start, DateTime? end = null) =>
        new() { Category = StateSpanCategory.DataExclusion, StartTimestamp = start, EndTimestamp = end };

    private static SensorGlucose Reading(DateTime at) => new() { Id = Guid.NewGuid(), Timestamp = at, Mgdl = 120 };
}
