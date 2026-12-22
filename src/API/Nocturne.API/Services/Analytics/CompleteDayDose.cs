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
    /// <paramref name="insulin"/> and <paramref name="basal"/> over <c>[startUtc, endUtc]</c>.
    /// </summary>
    /// <remarks>
    /// A day counts when it is over, the window holds all of it, its basal is exact
    /// (<see cref="DeliveredBasal.IsEstimatedWithin"/>) and a record of insulin starts in it. Without such a record the
    /// day's total is only the profile's schedule, and its boluses are missing.
    /// </remarks>
    public static void AddTo(
        DailyBasalBolusRatioResponse ratios,
        InsulinRecords insulin,
        DeliveredBasal basal,
        DateTime startUtc,
        DateTime endUtc,
        DateTimeOffset now,
        TimeZoneInfo timeZone)
    {
        var today = LocalSlotBinning.LocalDay(now.ToUnixTimeMilliseconds(), timeZone);
        var recorded = insulin.ManualBoluses.Concat(insulin.AlgorithmBoluses).Where(b => b.Insulin > 0).Select(b => b.Mills)
            .Concat(insulin.TempBasals.Select(t => t.StartMills))
            .Concat(insulin.BasalInjections.Where(i => i.Units > 0).Select(i => i.Mills))
            .Select(mills => LocalSlotBinning.LocalDay(mills, timeZone))
            .ToHashSet();

        // A report's window ends at the last millisecond of its last day.
        var (windowStart, windowEnd) = (startUtc.ToMills(), endUtc.ToMills() + 1);

        bool IsComplete(DateOnly day)
        {
            var (start, end) = (LocalSlotBinning.DayStartMills(day, timeZone), LocalSlotBinning.DayStartMills(day.AddDays(1), timeZone));
            return day < today
                && start >= windowStart
                && end <= windowEnd
                && recorded.Contains(day)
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
