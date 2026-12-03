using FluentAssertions;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;
using Xunit;

namespace Nocturne.API.Tests.Services.Analytics;

public class LoopAnalysisRangeFactsTests
{
    private const long Hour = 3_600_000;
    private static readonly long From = new DateTimeOffset(2026, 6, 9, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static TherapySegment Segment(long startHours, long endHours, double? dia) =>
        new(From + startHours * Hour, From + endHours * Hour,
            new TherapySnapshot(dia, TherapySnapshot.DefaultCarbsPerHour, null, null, 0, null, null));

    private static SettingsEvidenceDiaSpan Span(long startHours, long endHours, double? hours) =>
        new() { From = (From + startHours * Hour).ToUtcDateTime(), To = (From + endHours * Hour).ToUtcDateTime(), Hours = hours };

    [Fact]
    public void DiaSpans_JoinNeighbouringSegmentsWithTheSameDia_AndClipToTheRange()
    {
        var timeline = new TherapyTimeline([
            Segment(-48, 10, 5.0),
            Segment(10, 20, 5.0),
            Segment(20, 30, 6.0),
            Segment(30, 100, null),
        ]);

        LoopAnalysisService.DiaSpansOf(timeline, From, From + 48 * Hour).Should().BeEquivalentTo(
            [Span(0, 20, 5.0), Span(20, 30, 6.0), Span(30, 48, null)],
            o => o.WithStrictOrdering());
    }

    [Fact]
    public void DiaSpans_LeaveOutSegmentsOutsideTheRange()
    {
        var timeline = new TherapyTimeline([Segment(-48, -24, 4.0), Segment(-24, 100, 5.0)]);

        LoopAnalysisService.DiaSpansOf(timeline, From, From + 24 * Hour).Should().BeEquivalentTo([Span(0, 24, 5.0)]);
    }
}
