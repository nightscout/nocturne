using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ChartData;

/// <summary>
/// Builds basal delivery series from TempBasal records and profile-inferred rates.
/// Gaps in TempBasal coverage are filled from <see cref="ScheduledBasal"/>,
/// stepping at its exact boundaries; when no TempBasal records exist the
/// entire series is inferred from it. Time neither covers starts with a point of no rate, and so does a gap
/// before <see cref="VisibleHistory.BasalReadableFrom"/>, which the schedule does not fill.
/// </summary>
public interface IBasalSeriesBuilder
{
    /// <summary>
    /// Build a basal delivery series for the given time window.
    /// </summary>
    /// <param name="tempBasals">
    /// Temp basals as delivered, as <c>StatisticsService.ClipOverlappingTempBasals</c> returns them (may be empty)
    /// </param>
    /// <param name="startTime">Start of the time range in Unix milliseconds</param>
    /// <param name="endTime">End of the time range in Unix milliseconds</param>
    /// <param name="overrides">The override scale factors that scale the profile's rate, as <see cref="ScheduledBasal"/> reads them</param>
    /// <param name="visibleFrom">
    /// The edge of a history-clamped reader (<see cref="CategoryReadContextExtensions.HistoryVisibleFrom"/>), or null for
    /// a reader of all history
    /// </param>
    /// <param name="ct">Cancels the operation</param>
    Task<List<BasalPoint>> BuildAsync(
        List<TempBasal> tempBasals,
        long startTime,
        long endTime,
        IReadOnlyList<ScaleFactorInterval> overrides,
        long? visibleFrom,
        CancellationToken ct = default
    );
}
