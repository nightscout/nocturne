using Nocturne.Core.Models;

namespace Nocturne.API.Services.ChartData;

/// <summary>
/// The upper limit of a basal axis: at least 2.5 times the scheduled rate, or
/// <see cref="UnscheduledMax"/> where no schedule is in force, and never below the highest rate drawn.
/// </summary>
internal static class BasalAxis
{
    public const double UnscheduledMax = 2.5;

    public static double MaxRate(double? scheduledRate, IReadOnlyCollection<BasalPoint> series) =>
        Math.Max(
            scheduledRate * 2.5 ?? UnscheduledMax,
            series.Count > 0 ? series.Max(b => b.Rate) : 0);
}
