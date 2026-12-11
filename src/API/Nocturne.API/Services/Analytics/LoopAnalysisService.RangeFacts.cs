using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// The facts about a range's data that the Settings evidence and Meals and events pages state beside
/// their figures: how its meals reached the loop, how much of it has CGM readings, and the DIA its
/// insulin on board was read with.
/// </summary>
internal sealed partial class LoopAnalysisService
{
    /// <summary>
    /// <see cref="MealAnnouncement.Profile(DailyProfileInputs, IntervalSet, IntervalSet, bool)"/> over
    /// the range's analysed time up to now: a range that ends in the future has no meals there to count.
    /// </summary>
    private static MealAnnouncementProfile? MealAnnouncementOf(
        DailyProfileInputs series,
        LoopAnalysisMaskSources sources,
        LoopAnalysisMask mask,
        Window range,
        LoopAnalysisFilter filter,
        bool requireCorroboration) =>
        MealAnnouncement.Profile(
            series,
            IntervalSet.Of(sources.DataExclusions),
            mask.Analysed.Intersect(IntervalSet.Of(range.From, Math.Min(range.To, filter.Now.ToMills()))),
            requireCorroboration);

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
    /// <see cref="InsulinActionTimes.Of"/> over the range: the records the IOB series was built from,
    /// the ticks it gave, and the therapy timeline it read the settings' DIA from.
    /// </summary>
    private static SettingsEvidenceInsulinAction InsulinActionOf(
        Common common, SettingsEvidenceInputs inputs, Window range, TimeZoneInfo zone) =>
        InsulinActionTimes.Of(
            common.Boluses.Select(b => (b.Mills, b.Insulin, b.InsulinContext)),
            common.TempBasals.Select(t => (t.StartMills, t.InsulinContext)),
            inputs.Series.IobCob,
            inputs.Therapy,
            range.From,
            range.To,
            zone);
}
