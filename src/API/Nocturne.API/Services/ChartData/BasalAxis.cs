using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ChartData;

/// <summary>
/// The upper limit of a basal axis: the highest rate drawn, by the rule of <see cref="HighestDelivered"/>, or the highest
/// scheduled rate drawn with it when that is higher, and 0 for a series with none. The chart adds headroom.
/// </summary>
internal static class BasalAxis
{
    public static double MaxRate(IReadOnlyCollection<BasalPoint> series) =>
        Math.Max(Highest(series.Select(b => (b.Drawn?.Rate ?? b.Rate, b.IsMomentary))) ?? 0, series.Max(b => b.ScheduledRate) ?? 0);

    /// <summary>
    /// The highest rate of basal alone (<see cref="BasalPoint.BasalRate"/>), a momentary one
    /// (<see cref="TempBasal.IsMomentary"/>) only when no other is above zero; null when no rate is known.
    /// </summary>
    public static double? HighestDelivered(IReadOnlyCollection<BasalPoint> series) =>
        Highest(series.Select(b => (b.BasalRate, b.IsMomentary)));

    /// <summary>
    /// <see cref="HighestDelivered"/> of <paramref name="rates"/> when a momentary one is above it; null when every
    /// rate fits an axis.
    /// </summary>
    public static double? CutAbove(IEnumerable<(double? Rate, bool IsMomentary)> rates)
    {
        var all = rates.ToList();
        return Highest(all) is { } highest && all.Max(r => r.Rate) > highest ? highest : null;
    }

    private static double? Highest(IEnumerable<(double? Rate, bool IsMomentary)> rates)
    {
        double? held = null, any = null;
        foreach (var (rate, momentary) in rates)
        {
            if (rate is not { } value)
                continue;
            any = Math.Max(any ?? value, value);
            if (!momentary)
                held = Math.Max(held ?? value, value);
        }
        return held > 0 ? held : any;
    }
}
