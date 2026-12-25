using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// Tells the step records that hold a whole day's total from those that say when the steps were taken. A day total
/// counts toward its day, but its time is only a stamp: no bar and no walk may be read from it.
/// </summary>
/// <remarks>
/// No field of a stored record says which kind it is. Oura and Glooko send day totals only, at whatever time they stamp
/// them. The records of any other source are day totals on a day when it stamped each of them at the day's first instant:
/// a total that is sent again without a sync identifier is stored twice. A source that sends steps through the day
/// therefore reads as one from midnight until its next record.
/// </remarks>
public static class DailyStepTotals
{
    private static readonly HashSet<string> DayTotalSources =
        new([DataSources.OuraConnector, DataSources.GlookoConnector], StringComparer.OrdinalIgnoreCase);

    /// <summary>The day totals among <paramref name="records"/>, by reference.</summary>
    /// <param name="records">Every step record of the days in question: one left out could be what shows a source to send
    /// steps through the day.</param>
    /// <param name="zone">The patient's zone.</param>
    public static IReadOnlySet<StepCount> Of(IReadOnlyCollection<StepCount> records, TimeZoneInfo zone)
    {
        var totals = new HashSet<StepCount>(ReferenceEqualityComparer.Instance);

        // Records read through another server all carry the reading connector as their data source; the device tells the
        // apps that wrote them apart.
        var perSourceDay = records.GroupBy(r => (
            Source: r.DataSource ?? string.Empty,
            Writer: r.Device ?? r.EnteredBy ?? string.Empty,
            Day: LocalSlotBinning.LocalDay(r.Mills, zone)));
        foreach (var group in perSourceDay)
        {
            var midnight = LocalSlotBinning.DayStartMills(group.Key.Day, zone);
            if (DayTotalSources.Contains(group.Key.Source)
                || DayTotalSources.Contains(group.Key.Writer)
                || group.All(r => r.Mills == midnight))
                totals.UnionWith(group);
        }

        return totals;
    }
}
