using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.LongHigh"/>: a high longer than <see cref="MinimumMs"/> with no carb
/// entry and no unannounced rise from <see cref="CarbFreeBeforeMs"/> before it starts to its end. Each
/// records its mean, its length and the day of the infusion site it started on, from the last site
/// change (<see cref="RecurringEventsInputs.SiteChanges"/>) less than <see cref="SiteChangeLookbackMs"/> before it.
/// </summary>
/// <remarks>
/// The breakdown is by site day when at least half the highs have one, and by time of day otherwise.
/// </remarks>
public static class LongHighDetector
{
    public const long MinimumMs = 3 * LocalSlotBinning.HourMs;

    /// <summary>A meal eaten up to an hour before a high is still climbing into it.</summary>
    public const long CarbFreeBeforeMs = LocalSlotBinning.HourMs;

    /// <summary>A site is rarely worn longer: a change further back was likely not recorded since.</summary>
    public const long SiteChangeLookbackMs = 10 * DayMs;

    private const long DayMs = 24 * LocalSlotBinning.HourMs;

    internal static Detection Detect(RecurringEventsContext c)
    {
        var found = new List<Found>();
        var siteDays = new List<int>();
        foreach (var high in c.Highs)
        {
            if (high.End - high.Start <= MinimumMs || !c.Counts(high.Start)
                || c.AnyCarbs(high.Start - CarbFreeBeforeMs, high.End)
                || c.AnyRise(high.Start - CarbFreeBeforeMs, high.End))
                continue;

            var readings = c.ReadingsBetween(high.Start, high.End - 1).ToList();
            var occurrence = c.Occurrence(high.Start);
            occurrence.Mean = readings.Count > 0 ? SlotSummary.Round(readings.Average(r => r.Mgdl)) : null;
            occurrence.MeanIsEstimate = readings.Any(r => r.OutsideSensorRange is not null);
            occurrence.Minutes = SlotSummary.Round(high.Minutes);
            occurrence.SetPeak(high.Extreme);
            if (c.LastSiteChange(high.Start) is { } change && high.Start - change < SiteChangeLookbackMs)
            {
                occurrence.SiteDay = (int)((high.Start - change) / DayMs) + 1;
                siteDays.Add(occurrence.SiteDay.Value);
            }
            found.Add(new Found(high.Start, occurrence));
        }

        var breakdown = siteDays.Count > 0 && siteDays.Count * 2 >= found.Count
            ? RecurringEventBreakdowns.ByKey(RecurringEventBreakdownKind.SiteDay, siteDays, found.Count, static (b, k) => b.SiteDay = k)
            : RecurringEventBreakdowns.TimeOfDay(c, found);
        return new Detection(found, breakdown);
    }
}
