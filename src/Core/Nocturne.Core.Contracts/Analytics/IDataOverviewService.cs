using Nocturne.Core.Models.Services;

namespace Nocturne.Core.Contracts.Analytics;

/// <summary>
/// Service for aggregating data overview statistics across all data types
/// </summary>
public interface IDataOverviewService
{
    Task<YearSummaryResponse> GetYearSummaryAsync(int year, string[]? dataSources = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get the list of years that contain data and available data sources
    /// </summary>
    Task<DataOverviewYearsResponse> GetAvailableYearsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get day-level aggregated counts and average glucose for a given year. Null
    /// <paramref name="dataSources"/> reads every source.
    /// </summary>
    Task<DailySummaryResponse> GetDailySummaryAsync(int year, string[]? dataSources = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get monthly GRI (Glycemia Risk Index) scores for a given year. Null <paramref name="dataSources"/>
    /// reads every source.
    /// </summary>
    Task<GriTimelineResponse> GetGriTimelineAsync(int year, string[]? dataSources = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get the estimated-HbA1c timeline for a given year: one point per day whose trailing 90-day glucose
    /// window has enough readings, each day's contribution weighted by recency so the estimate tracks how a
    /// lab HbA1c reflects glucose exposure. Null <paramref name="dataSources"/> reads every source.
    /// </summary>
    Task<EHbA1cTimelineResponse> GetEHbA1cTimelineAsync(int year, string[]? dataSources = null, CancellationToken cancellationToken = default);
}
