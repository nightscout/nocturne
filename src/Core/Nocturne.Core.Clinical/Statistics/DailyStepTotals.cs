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

        var perSourceDay = records.GroupBy(r => (Source: SourceOf(r), Day: LocalSlotBinning.LocalDay(r.Mills, zone)));
        foreach (var group in perSourceDay)
        {
            var midnight = LocalSlotBinning.DayStartMills(group.Key.Day, zone);
            if (DayTotalSources.Contains(group.Key.Source)
                || group.All(r => r.Mills == midnight))
                totals.UnionWith(group);
        }

        return totals;
    }

    /// <summary>
    /// The data source, or the device where a relay (<see cref="DataSources.IsRelay"/>) or no source is named. Glooko is
    /// a relay too, but its own name says what its records are. A Glooko record read through another relay names the
    /// connector as its device; an Oura one names a device that other apps can send too, so it is a day total only at
    /// midnight.
    /// </summary>
    private static string SourceOf(StepCount record)
    {
        var source = record.DataSource;
        return !string.IsNullOrEmpty(source) && (DayTotalSources.Contains(source) || !DataSources.IsRelay(source))
            ? source
            : record.Device ?? record.EnteredBy ?? string.Empty;
    }
}
