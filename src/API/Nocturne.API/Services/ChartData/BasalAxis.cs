using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ChartData;

/// <summary>
/// The upper limit of a basal axis: the higher of <see cref="HighestDelivered"/> and the scheduled rates drawn with
/// the delivered ones, and 0 for a series with none. The chart adds headroom.
/// </summary>
internal static class BasalAxis
{
    public static double MaxRate(IReadOnlyCollection<BasalPoint> series) =>
        Math.Max(HighestDelivered(series) ?? 0, series.Max(b => b.ScheduledRate) ?? 0);

    /// <summary>
    /// The highest delivered rate, a momentary one (<see cref="TempBasal.IsMomentary"/>) only when no other is above
    /// zero; null when no rate is known.
    /// </summary>
    public static double? HighestDelivered(IReadOnlyCollection<BasalPoint> series) =>
        series.Where(b => !b.IsMomentary).Max(b => b.Rate) is > 0 and var held ? held : series.Max(b => b.Rate);
}
