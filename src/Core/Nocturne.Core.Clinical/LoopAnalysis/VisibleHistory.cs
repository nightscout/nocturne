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
    /// <summary>How long after the edge a dose that the clamp hides is waited for.</summary>
    private static readonly long HiddenRunMs = (long)Bolus.MaxExtendedDuration.TotalMilliseconds;

    /// <summary>
    /// The first instant whose look back of <paramref name="lookbackMs"/> lies wholly after
    /// <paramref name="visibleFrom"/>; <see cref="long.MinValue"/> where all history is visible.
    /// </summary>
    /// <param name="visibleFrom">See <see cref="Nocturne.Core.Models.LoopAnalysis.LoopAnalysisFilter.HistoryVisibleFrom"/>.</param>
    public static long ReadableFrom(long? visibleFrom, long lookbackMs) =>
        visibleFrom is { } edge ? edge + lookbackMs : long.MinValue;

    /// <summary>
    /// The first instant at which a reader who sees no temp basal is told that the schedule ran, or that no temp basal did;
    /// before it, a temp basal the clamp hides by its start could still run, so the basal is unknown. It waits for as long
    /// as <see cref="InsulinReadableFrom"/> waits for a hidden dose to end, with the same limit. A visible temp basal does
    /// not end the wait, since another source's hidden one can run on beside it.
    /// </summary>
    /// <param name="visibleFrom">As for <see cref="ReadableFrom"/>.</param>
    public static long BasalReadableFrom(long? visibleFrom) =>
        ReadableFrom(visibleFrom, HiddenRunMs);

    /// <summary>
    /// The first instant at which a reader gets an insulin on board calculated from the visible doses; before it, the
    /// calculated value is unknown. The clamp hides a dose by its start, so this waits for the longest extended bolus and
    /// then for its action.
    /// </summary>
    /// <remarks>
    /// The wait is the same whether or not a dose is hidden: one that followed the hidden doses would tell the reader of
    /// them. So two rare ones are not waited for, and a value can lack them: a temp basal
    /// (<see cref="TempBasal.MaxDuration"/>) that ran on for more than <see cref="Bolus.MaxExtendedDuration"/> after the
    /// edge, since a wait for it would leave most readers no value at the present, and the end of an extended bolus whose
    /// own insulin acts longer than any visible dose or setting says.
    /// </remarks>
    /// <param name="visibleFrom">As for <see cref="ReadableFrom"/>.</param>
    /// <param name="longestDiaMs"><see cref="IobCobSeries.LongestDiaMs"/> from the edge on.</param>
    public static long InsulinReadableFrom(long? visibleFrom, long longestDiaMs) =>
        ReadableFrom(visibleFrom, HiddenRunMs + longestDiaMs);

    /// <summary>
    /// Whether a reader gets a carbs on board calculated at <paramref name="mills"/> from the visible meals. The insulin
    /// that acts beside a meal delays it, and a meal is absorbed after the one before it, so a visible meal from before
    /// <paramref name="insulinReadableFrom"/> may be on board for longer than it seems. There is no value while one is
    /// recent or still on board.
    /// </summary>
    /// <remarks>
    /// How long a hidden meal takes has no limit, so a value can lack one that is still absorbed at
    /// <paramref name="insulinReadableFrom"/>, 12 hours and an insulin action time after the edge, or the end of a visible
    /// one that hidden doses or meals delayed.
    /// </remarks>
    /// <param name="mills">The time of the value, in Unix milliseconds.</param>
    /// <param name="insulinReadableFrom"><see cref="InsulinReadableFrom"/>.</param>
    /// <param name="carbIntakes">The visible meals up to <paramref name="mills"/>.</param>
    /// <param name="onBoard">The carbs on board at <paramref name="mills"/> of only the meals given; null when unknown.</param>
    public static bool CarbsReadableAt(
        long mills, long insulinReadableFrom, IEnumerable<CarbIntake> carbIntakes, Func<List<CarbIntake>, double?> onBoard)
    {
        if (mills < insulinReadableFrom)
            return false;
        var before = carbIntakes.Where(c => c.Carbs > 0 && c.Mills < insulinReadableFrom).ToList();
        return before.Count == 0
            || before.Max(c => c.Mills) < mills - IIobCobReader.RecentCarbHours * LocalSlotBinning.HourMs
            && onBoard(before) == 0;
    }
}
