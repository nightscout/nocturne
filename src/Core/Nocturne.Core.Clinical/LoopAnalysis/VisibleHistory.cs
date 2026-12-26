using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// Where a history-clamped caller's hidden rows stop mattering: what a calculation reads in a look
/// back before an instant is hidden while the look back crosses the clamp's visible edge, so it
/// reads as absent, not as none.
/// </summary>
public static class VisibleHistory
{
    /// <summary>
    /// The first instant whose look back of <paramref name="lookbackMs"/> lies wholly after
    /// <paramref name="visibleFrom"/>; <see cref="long.MinValue"/> where all history is visible.
    /// </summary>
    /// <param name="visibleFrom">See <see cref="Nocturne.Core.Models.LoopAnalysis.LoopAnalysisFilter.HistoryVisibleFrom"/>.</param>
    public static long ReadableFrom(long? visibleFrom, long lookbackMs) =>
        visibleFrom is { } edge ? edge + lookbackMs : long.MinValue;

    /// <summary>
    /// The first instant at which insulin on board calculated from the visible doses is whole; before it, the
    /// calculated value is unknown. The clamp hides a dose by its start, so this waits for the longest extended bolus and
    /// then for its action.
    /// </summary>
    /// <remarks>
    /// The wait is the same whether or not a dose is hidden: one that followed the hidden doses would tell the reader of
    /// them. A temp basal can run longer (<see cref="TempBasal.MaxDuration"/>), and one that ran on for more than
    /// <see cref="Bolus.MaxExtendedDuration"/> after the edge is not waited for: that would leave no value at the present.
    /// </remarks>
    /// <param name="visibleFrom">As for <see cref="ReadableFrom"/>.</param>
    /// <param name="longestDiaMs"><see cref="IobCobSeries.LongestDiaMs"/> from the edge on.</param>
    public static long InsulinReadableFrom(long? visibleFrom, long longestDiaMs) =>
        ReadableFrom(visibleFrom, (long)Bolus.MaxExtendedDuration.TotalMilliseconds + longestDiaMs);

    /// <summary>
    /// Whether carbs on board calculated at <paramref name="mills"/> are whole: no hidden meal is still absorbed, and
    /// each recent visible one was eaten after <paramref name="insulinReadableFrom"/>, since the insulin that acts beside
    /// a meal delays it.
    /// </summary>
    public static bool CarbsReadableAt(long mills, long insulinReadableFrom, IEnumerable<long> carbMills) =>
        mills >= insulinReadableFrom
        && !carbMills.Any(c => c < insulinReadableFrom && c <= mills
            && c >= mills - IIobCobReader.RecentCarbHours * LocalSlotBinning.HourMs);
}
