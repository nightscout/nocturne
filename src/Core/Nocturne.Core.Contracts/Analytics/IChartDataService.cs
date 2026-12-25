using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Analytics;

/// <summary>
/// Service for computing pre-calculated dashboard chart data.
/// Orchestrates profile loading, data fetching, IOB/COB calculation,
/// basal series construction, treatment categorization, and state span mapping.
/// </summary>
/// <seealso cref="IEntryService"/>
/// <seealso cref="Treatments.ITreatmentService"/>
/// <seealso cref="Treatments.IIobCalculator"/>
public interface IChartDataService
{
    /// <summary>
    /// Build the complete dashboard chart data for a given time range.
    /// </summary>
    /// <param name="startTime">Start of the time range in Unix milliseconds</param>
    /// <param name="endTime">End of the time range in Unix milliseconds</param>
    /// <param name="intervalMinutes">Interval for IOB/COB series sampling (1-60)</param>
    /// <param name="includeHealthSeries">Whether to load the heart-rate and step series; when false both are empty</param>
    /// <param name="cancellationToken">Stops the build.</param>
    /// <returns>Fully populated dashboard chart data DTO</returns>
    Task<DashboardChartData> GetDashboardChartDataAsync(
        long startTime,
        long endTime,
        int intervalMinutes,
        bool includeHealthSeries,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Build the basal delivery series from <paramref name="startTime"/> to <paramref name="endTime"/>, in
    /// Unix milliseconds, without running the full IOB/COB compute pipeline.
    /// </summary>
    Task<List<BasalPoint>> GetBasalSeriesAsync(
        long startTime,
        long endTime,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="GetBasalSeriesAsync"/> with the upper limit of the axis it is drawn on, the one
    /// <see cref="DashboardChartData.MaxBasalRate"/> holds. As on the dashboard chart, there is no point when no rate
    /// is known and nothing shows that the person is on a pump.
    /// </summary>
    Task<BasalSeriesResponse> GetBasalSeriesWithAxisAsync(
        long startTime,
        long endTime,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Build the basal delivery spans overlapping <paramref name="startTime"/> to
    /// <paramref name="endTime"/>, in Unix milliseconds, as the dashboard chart draws them, without running
    /// the full IOB/COB compute pipeline.
    /// </summary>
    /// <returns>Unclipped delivery spans: one that began before the range is returned whole</returns>
    Task<List<BasalDeliverySpanDto>> GetBasalDeliverySpansAsync(
        long startTime,
        long endTime,
        CancellationToken cancellationToken = default
    );
}
