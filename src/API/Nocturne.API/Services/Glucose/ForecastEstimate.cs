using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// Whether a forecast rests on a stand-in (<see cref="SensorGlucose.OutsideSensorRange"/>) and so is only an
/// estimate. The forecast is served all the same: alerts read it, and without one they would stay silent.
/// </summary>
internal static class ForecastEstimate
{
    private const int MaxReadings = 60;

    /// <summary>A loop can write its start to the whole second, just before the reading it started from.</summary>
    private const long WholeSecondMills = 999;

    /// <summary>
    /// Whether the newest of <paramref name="readings"/>, or one within <see cref="OrefGlucose.StatusWindow"/> before it, is a stand-in.
    /// </summary>
    public static bool Of(IEnumerable<Entry> readings)
    {
        var read = readings.ToList();
        if (read.Count == 0)
            return false;
        var from = read.Max(r => r.Mills) - (long)OrefGlucose.StatusWindow.TotalMilliseconds;
        return read.Any(r => r.Mills >= from && SideOf(r) is not null);
    }

    /// <summary>
    /// <see cref="Of"/> for a forecast a loop computed at <paramref name="computedAtMills"/>, over the readings up to
    /// then. False when they cannot be read, so the forecast is served without the mark rather than not at all.
    /// </summary>
    public static async Task<bool> OfLoopAsync(
        IEntryService entries, long computedAtMills, ILogger logger, CancellationToken ct)
    {
        try
        {
            return Of(await entries.QueryEntriesAsync(
                new EntryQuery
                {
                    Type = "sgv",
                    Count = MaxReadings,
                    FromMills = computedAtMills - (long)OrefGlucose.StatusWindow.TotalMilliseconds,
                    ToMills = computedAtMills + WholeSecondMills,
                },
                ct));
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "The readings behind a loop's forecast could not be read, so it is not marked as an estimate");
            return false;
        }
    }

    /// <summary>How far the glucose a loop recorded may be from the reading it is taken to be: a unit conversion apart.</summary>
    private const double SameReadingMgdl = 1;

    /// <summary>Snapshots no further apart than this share one read of the readings, so a gap of months is not read.</summary>
    private static readonly long SharedReadMills = (long)TimeSpan.FromDays(1).TotalMilliseconds;

    /// <summary>
    /// Marks each of <paramref name="snapshots"/> as <see cref="OfLoopAsync"/> does, and with the side of the newest
    /// reading up to then when the loop recorded that reading's value. Those whose readings cannot be read are left
    /// unmarked.
    /// </summary>
    public static async Task MarkAsync(
        IEntryService entries, IReadOnlyCollection<ApsSnapshot> snapshots, ILogger logger, CancellationToken ct)
    {
        var run = new List<ApsSnapshot>();
        foreach (var snapshot in snapshots.OrderBy(ComputedAt))
        {
            if (run.Count > 0 && ComputedAt(snapshot) - ComputedAt(run[^1]) > SharedReadMills)
            {
                await MarkRunAsync(entries, run, logger, ct);
                run.Clear();
            }
            run.Add(snapshot);
        }
        if (run.Count > 0)
            await MarkRunAsync(entries, run, logger, ct);
    }

    private static long ComputedAt(ApsSnapshot snapshot) => snapshot.PredictedStartMills ?? snapshot.Mills;

    /// <summary>Marks decisions that share one read, which are in the order they were computed.</summary>
    private static async Task MarkRunAsync(IEntryService entries, List<ApsSnapshot> run, ILogger logger, CancellationToken ct)
    {
        var window = (long)OrefGlucose.StatusWindow.TotalMilliseconds;
        List<Entry> readings;
        try
        {
            readings =
            [
                .. (await entries.QueryEntriesAsync(
                    new EntryQuery
                    {
                        Type = "sgv",
                        Count = int.MaxValue,
                        FromMills = ComputedAt(run[0]) - window,
                        ToMills = ComputedAt(run[^1]) + WholeSecondMills,
                    },
                    ct)).OrderBy(r => r.Mills),
            ];
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "The readings behind recorded loop decisions could not be read, so those decisions are not marked");
            return;
        }

        var standIns = readings.Where(r => SideOf(r) is not null).ToList();
        if (standIns.Count == 0)
            return;

        foreach (var snapshot in run)
        {
            var computedAt = ComputedAt(snapshot);
            snapshot.ForecastIsEstimate = NewestIn(standIns, computedAt) is not null;
            if (NewestIn(readings, computedAt) is { } read && SideOf(read) is { } side
                && snapshot.CurrentBg is { } used && Math.Abs(used - read.GlucoseMgdl()) <= SameReadingMgdl)
                snapshot.CurrentBgOutsideSensorRange = side;
        }

        Entry? NewestIn(List<Entry> sorted, long computedAt)
        {
            var i = SortedSearch.FirstEndingAfter(sorted, computedAt + WholeSecondMills, static r => r.Mills) - 1;
            return i >= 0 && sorted[i].Mills >= computedAt - window ? sorted[i] : null;
        }
    }

    private static SensorRangeSide? SideOf(Entry reading) => SensorGlucoseWireFields.ParseRangeSide(reading.OutsideSensorRange);
}
