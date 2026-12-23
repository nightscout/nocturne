using Nocturne.Core.Models;

namespace Nocturne.API.Services.ChartData;

/// <summary>
/// The upper limit of a basal axis: the highest of the delivered rates and the scheduled rates
/// drawn with them, and 0 for a series with none. The chart adds headroom.
/// </summary>
internal static class BasalAxis
{
    public static double MaxRate(IReadOnlyCollection<BasalPoint> series) =>
        series.Count > 0 ? series.Max(b => Math.Max(b.Rate ?? 0, b.ScheduledRate ?? 0)) : 0;
}
