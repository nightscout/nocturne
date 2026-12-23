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
    /// <summary>How far before its newest reading oref reads for the change it carries forward.</summary>
    private static readonly TimeSpan Lookback = TimeSpan.FromMinutes(47.5);

    private const int MaxReadings = 60;

    /// <summary>A loop can write its start to the whole second, just before the reading it started from.</summary>
    private const long WholeSecondMills = 999;

    /// <summary>
    /// Whether the newest of <paramref name="readings"/>, or one within <see cref="Lookback"/> before it, is a stand-in.
    /// </summary>
    public static bool Of(IEnumerable<Entry> readings)
    {
        var read = readings.ToList();
        if (read.Count == 0)
            return false;
        var from = read.Max(r => r.Mills) - (long)Lookback.TotalMilliseconds;
        return read.Any(r => r.Mills >= from && SensorGlucoseWireFields.ParseRangeSide(r.OutsideSensorRange) is not null);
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
                    FromMills = computedAtMills - (long)Lookback.TotalMilliseconds,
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
}
