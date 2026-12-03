using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// The facts about a range's data that the Settings evidence and Meals and events pages state beside
/// their figures: how its meals reached the loop, how much of it has CGM readings, and the DIA its
/// calculated IOB used.
/// </summary>
internal sealed partial class LoopAnalysisService
{
    /// <summary>
    /// <see cref="MealAnnouncement.Profile(DailyProfileInputs, IntervalSet, IntervalSet)"/> over the
    /// range's analysed time up to now: a range that ends in the future has no meals there to count.
    /// </summary>
    private static MealAnnouncementProfile? MealAnnouncementOf(
        DailyProfileInputs series, LoopAnalysisMaskSources sources, LoopAnalysisMask mask, Window range, LoopAnalysisFilter filter) =>
        MealAnnouncement.Profile(
            series,
            IntervalSet.Of(sources.DataExclusions),
            mask.Analysed.Intersect(IntervalSet.Of(range.From, Math.Min(range.To, filter.Now.ToMills()))));

    /// <summary>
    /// The share of the range's expected CGM readings present, as Loop health reads its
    /// <see cref="LoopHealthActivity.CgmActivePercent"/> (<see cref="CalculateLoopHealth"/>): over the
    /// whole range, unmasked, each registered CGM at its own cadence.
    /// </summary>
    private double? CgmActivePercentOf(Common common, Window range)
    {
        var start = range.From.ToUtcDateTime();
        var end = range.To.ToUtcDateTime();
        return aidSystemMetrics.Calculate(
            new AidSystemMetricsRecords(
                common.Devices,
                [],
                [],
                null,
                [.. common.Glucose.Where(g => g.Mills >= range.From && g.Mills < range.To)],
                null,
                null),
            start,
            end,
            common.DeviceDates).CgmActivePercent;
    }

    /// <summary>
    /// The DIA of each <see cref="TherapySegment"/> of <paramref name="timeline"/> over the range,
    /// neighbouring segments with the same DIA joined: the profile history, not only the profile now.
    /// </summary>
    internal static List<SettingsEvidenceDiaSpan> DiaSpansOf(TherapyTimeline timeline, long from, long to)
    {
        var spans = new List<(long From, long To, double? Hours)>();
        foreach (var segment in timeline.Segments)
        {
            var start = Math.Max(segment.StartMills, from);
            var end = Math.Min(segment.EndMills, to);
            if (end <= start)
                continue;
            var hours = segment.Snapshot.Dia;
            if (spans.Count > 0 && spans[^1].Hours == hours && spans[^1].To == start)
                spans[^1] = spans[^1] with { To = end };
            else
                spans.Add((start, end, hours));
        }
        return [.. spans.Select(s => new SettingsEvidenceDiaSpan { From = s.From.ToUtcDateTime(), To = s.To.ToUtcDateTime(), Hours = s.Hours })];
    }
}
