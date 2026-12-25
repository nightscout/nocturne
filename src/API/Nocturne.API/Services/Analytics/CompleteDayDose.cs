using System.Globalization;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Analytics;

/// <summary>The average daily dose over the days whose insulin is all known, for a figure a person packs insulin by.</summary>
public static class CompleteDayDose
{
    /// <summary>
    /// Sets <see cref="DailyBasalBolusRatioResponse.CompleteDayAverageTdd"/> and
    /// <see cref="DailyBasalBolusRatioResponse.CompleteDays"/> of <paramref name="ratios"/>, which were computed from
    /// <paramref name="insulin"/> and <paramref name="basal"/> over a window from <paramref name="startUtc"/>.
    /// </summary>
    /// <remarks>
    /// A day counts when it is over, has an exact basal (<see cref="DeliveredBasal.IsEstimatedWithin"/>) and holds a bolus,
    /// and the days before and after it hold a record of insulin that starts in the window, so the day lies wholly in it. A
    /// day on which an uploader starts or stops has no such neighbour: the schedule fills its basal, so only that shows that
    /// boluses are missing. A hole that holds no whole local day is not seen, and can lower the one or two days it touches.
    /// </remarks>
    public static void AddTo(
        DailyBasalBolusRatioResponse ratios,
        InsulinRecords insulin,
        DeliveredBasal basal,
        DateTime startUtc,
        DateTimeOffset now,
        TimeZoneInfo timeZone)
    {
        var today = LocalSlotBinning.LocalDay(now.ToUnixTimeMilliseconds(), timeZone);
        HashSet<DateOnly> DaysOf(IEnumerable<long> mills) => [.. mills.Select(at => LocalSlotBinning.LocalDay(at, timeZone))];

        var withBolus = DaysOf(insulin.ManualBoluses.Concat(insulin.AlgorithmBoluses).Where(b => b.Insulin > 0).Select(b => b.Mills));
        // The temp basals are read from before the window, for one that runs into it.
        var recorded = DaysOf(insulin.TempBasals.Select(t => t.StartMills).Where(at => at >= startUtc.ToMills())
            .Concat(insulin.BasalInjections.Where(i => i.Units > 0).Select(i => i.Mills)));
        recorded.UnionWith(withBolus);

        bool IsComplete(DateOnly day)
        {
            var (start, end) = (LocalSlotBinning.DayStartMills(day, timeZone), LocalSlotBinning.DayStartMills(day.AddDays(1), timeZone));
            return day < today
                && withBolus.Contains(day)
                && recorded.Contains(day.AddDays(-1))
                && recorded.Contains(day.AddDays(1))
                && !basal.IsEstimatedWithin(start, end);
        }

        var complete = ratios.DailyData
            .Where(d => d.Total > 0)
            .Select(d => (Day: DateOnly.ParseExact(d.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture), d.Total))
            .Where(d => IsComplete(d.Day))
            .ToList();

        ratios.CompleteDayAverageTdd = StatisticsService.CompleteDayAverage(complete, today) is { } average
            ? ScaledRounding.Round(average, 1)
            : null;
        ratios.CompleteDays = complete.Count;
    }
}
