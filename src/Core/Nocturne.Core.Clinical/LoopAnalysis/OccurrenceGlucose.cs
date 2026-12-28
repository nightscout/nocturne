using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>A reading written onto an occurrence, with the side of the sensor's range it was past.</summary>
internal static class OccurrenceGlucose
{
    public static void SetStart(this RecurringEventOccurrence occurrence, GlucoseSample start)
    {
        occurrence.StartGlucose = SlotSummary.Round(start.Mgdl);
        occurrence.StartOutsideSensorRange = start.OutsideSensorRange;
    }

    public static void SetPeak(this RecurringEventOccurrence occurrence, GlucoseSample peak)
    {
        occurrence.Peak = SlotSummary.Round(peak.Mgdl);
        occurrence.PeakOutsideSensorRange = peak.OutsideSensorRange;
    }

    /// <summary>
    /// How far glucose went from <paramref name="from"/> to <paramref name="to"/>. Null when either is a stand-in: the
    /// rule still counts the change, but how large it was is not known.
    /// </summary>
    public static double? Change(GlucoseSample from, GlucoseSample to) =>
        from.OutsideSensorRange is null && to.OutsideSensorRange is null ? SlotSummary.Round(to.Mgdl - from.Mgdl) : null;
}
