using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>
/// <see cref="RecurringEventKind.OvernightLow"/>: a low that starts from local <see cref="FromHour"/>
/// to <see cref="ToHour"/>. The breakdown is the <see cref="WindowHours"/>-hour window, starting on
/// the hour, that holds the most; the earliest on a tie.
/// </summary>
public static class OvernightLowDetector
{
    public const int FromHour = 0;

    public const int ToHour = 6;

    public const int WindowHours = 2;

    internal static Detection Detect(RecurringEventsContext c)
    {
        var found = new List<Found>();
        var byHour = new int[ToHour - FromHour];
        foreach (var low in c.Lows)
        {
            var hour = c.LocalHour(low.Start);
            if (!c.Counts(low.Start) || hour < FromHour || hour >= ToHour)
                continue;
            byHour[hour - FromHour]++;
            var occurrence = c.Occurrence(low.Start);
            occurrence.Nadir = SlotSummary.Round(low.Extreme.Mgdl);
            occurrence.NadirOutsideSensorRange = low.Extreme.OutsideSensorRange;
            occurrence.Minutes = SlotSummary.Round(low.Minutes);
            found.Add(new Found(low.Start, occurrence));
        }

        var best = 0;
        var bestCount = -1;
        for (var start = 0; start + WindowHours <= byHour.Length; start++)
        {
            var count = byHour.Skip(start).Take(WindowHours).Sum();
            if (count > bestCount)
            {
                best = start;
                bestCount = count;
            }
        }

        return new Detection(
            found,
            RecurringEventBreakdowns.Single(RecurringEventBreakdownKind.TwoHourWindow, bestCount, found.Count, b => b.StartHour = FromHour + best));
    }
}
