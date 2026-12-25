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
/// them. Any other record is one when it is stamped at the first instant of a local day and its source sent nothing else
/// that day. A source that sends steps through the day therefore reads as one from midnight until its second record.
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
        var perSourceDay = records
            .Select(record => (Record: record, Source: SourceOf(record)))
            .GroupBy(r => (r.Source, Day: LocalSlotBinning.LocalDay(r.Record.Mills, zone)));
        foreach (var group in perSourceDay)
        {
            if (DayTotalSources.Contains(group.Key.Source))
                totals.UnionWith(group.Select(r => r.Record));
            else if (group.Take(2).Count() == 1
                && group.First().Record is var only
                && only.Mills == LocalSlotBinning.DayStartMills(group.Key.Day, zone))
                totals.Add(only);
        }

        return totals;
    }

    /// <summary>Glooko's records carry no data source, only the connector's id as their device.</summary>
    private static string SourceOf(StepCount record) =>
        FirstNonEmpty(record.DataSource, record.Device, record.EnteredBy);

    private static string FirstNonEmpty(params ReadOnlySpan<string?> names)
    {
        foreach (var name in names)
        {
            if (!string.IsNullOrEmpty(name))
                return name;
        }

        return string.Empty;
    }
}
