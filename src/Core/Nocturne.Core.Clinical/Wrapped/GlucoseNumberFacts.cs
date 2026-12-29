using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// The Wrapped facts about the displayed numbers themselves: the favourite, the one never seen,
/// repeated digits and the milestone reading. Every reading counts once, at its displayed value.
/// </summary>
internal static class GlucoseNumberFacts
{
    internal const int RepeatedDigitsMinTimes = 100;

    internal const int RepeatedDigitsLabels = 5;

    /// <summary>The milestones a year's reading count can reach, largest first.</summary>
    internal static readonly int[] Milestones = [100_000, 50_000, 25_000];

    /// <summary>How many readings showed each displayed value, indexed by <see cref="DisplayedGlucose.Key"/>.</summary>
    internal static int[] CountKeys(GlucoseYearGrid grid, GlucoseUnit unit)
    {
        var counts = new int[DisplayedGlucose.MaxKey + 1];
        for (var i = 0; i < grid.Count; i++)
        {
            var key = DisplayedGlucose.Key(grid.Mgdl[i], unit);
            if (key >= 0 && key <= DisplayedGlucose.MaxKey)
                counts[key]++;
        }
        return counts;
    }

    /// <summary>
    /// The keys the repeated-digits histogram spans, both inclusive: 3.0 to 11.0 mmol/L or 54 to 200 mg/dL. In mmol/L the
    /// slide names every repeated value that was shown, so it starts at the lowest of them when that is below 3.0.
    /// </summary>
    internal static (int Low, int High) RepeatedDigitsKeys(int[] counts, GlucoseUnit unit) =>
        unit == GlucoseUnit.Mmol
            ? (RepeatedDigitKeys(unit).Where(key => counts[key] > 0).Append(30).Min(), 110)
            : (54, 200);

    /// <summary>
    /// The keys the favourite histogram spans, both inclusive: 2.2 to 16.6 mmol/L or 40 to 300 mg/dL, the range the
    /// slide is drawn over, widened to the favourite's own key when it falls outside, so its column is always there.
    /// </summary>
    internal static (int Low, int High) FavouriteKeys(int[] counts, GlucoseUnit unit)
    {
        var (low, high) = unit == GlucoseUnit.Mmol ? (22, 166) : (40, 300);
        return FavouriteKey(counts) is { } favourite ? (Math.Min(low, favourite), Math.Max(high, favourite)) : (low, high);
    }

    /// <summary>The counts of the keys <paramref name="keys"/> spans, both inclusive.</summary>
    internal static GlucoseHistogram Histogram(int[] counts, GlucoseUnit unit, (int Low, int High) keys) =>
        new(
            DisplayedGlucose.Value(keys.Low, unit),
            unit == GlucoseUnit.Mmol ? 0.1 : 1,
            counts[keys.Low..(keys.High + 1)]);

    /// <summary>The most shown displayed value; the lowest of equals.</summary>
    internal static FavouriteFact? Favourite(int[] counts, GlucoseUnit unit) =>
        FavouriteKey(counts) is { } key ? new FavouriteFact(DisplayedGlucose.Value(key, unit), counts[key]) : null;

    private static int? FavouriteKey(int[] counts)
    {
        var best = -1;
        for (var key = 0; key < counts.Length; key++)
        {
            if (counts[key] > 0 && (best < 0 || counts[key] > counts[best]))
                best = key;
        }
        return best < 0 ? null : best;
    }

    internal static NeverSeenFact? NeverSeen(int[] counts, GlucoseUnit unit)
    {
        var (low, high) = DisplayedGlucose.InRangeKeys(unit);
        var missing = -1;
        var unseen = 0;
        for (var key = low; key <= high; key++)
        {
            if (counts[key] > 0)
                continue;
            unseen++;
            missing = key;
        }

        var of = high - low + 1;
        return unseen == 1 ? new NeverSeenFact(DisplayedGlucose.Value(missing, unit), of - 1, of) : null;
    }

    /// <summary>
    /// mmol/L: a single digit repeated either side of the point (1.1 to 9.9). mg/dL: a palindrome
    /// of two or three digits (11 to 99, 101 to 595).
    /// </summary>
    internal static IEnumerable<int> RepeatedDigitKeys(GlucoseUnit unit)
    {
        for (var digit = 1; digit <= 9; digit++)
            yield return digit * 11;

        if (unit == GlucoseUnit.Mmol)
            yield break;

        for (var outer = 1; outer <= 9; outer++)
        {
            for (var middle = 0; middle <= 9; middle++)
            {
                var key = outer * 101 + middle * 10;
                if (key <= DisplayedGlucose.MaxKey)
                    yield return key;
            }
        }
    }

    internal static RepeatedDigitsFact? RepeatedDigits(int[] counts, GlucoseUnit unit)
    {
        var seen = RepeatedDigitKeys(unit).Where(key => counts[key] > 0).ToList();
        var times = seen.Sum(key => counts[key]);
        if (times < RepeatedDigitsMinTimes)
            return null;

        var labels = seen
            .OrderByDescending(key => counts[key])
            .ThenBy(key => key)
            .Take(RepeatedDigitsLabels)
            .Order()
            .Select(key => DisplayedGlucose.Value(key, unit))
            .ToList();

        return new RepeatedDigitsFact(
            seen.Select(key => DisplayedGlucose.Value(key, unit)).ToList(),
            seen.Select(key => counts[key]).ToList(),
            labels,
            times);
    }

    internal static MilestoneFact? Milestone(GlucoseYearGrid grid)
    {
        foreach (var nth in Milestones)
        {
            if (grid.Count < nth)
                continue;
            var reading = nth - 1;
            return new MilestoneFact(nth, grid.LocalTimeOfReading(reading), ScaledRounding.Round(grid.Mgdl[reading], 1), grid.Side[reading]);
        }
        return null;
    }
}
