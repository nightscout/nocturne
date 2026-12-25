using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Analytics;

/// <summary>
/// Interface for privacy-first analytics collection service
/// Collects anonymous usage data to help improve Nocturne while respecting user privacy
/// </summary>
public interface IAnalyticsService
{
    /// <summary>
    /// Track a call to an API path (e.g., "/api/v1/entries") with anonymous usage data.
    /// <paramref name="responseTime"/> is in milliseconds.
    /// </summary>
    Task TrackApiCallAsync(
        string endpoint,
        string method,
        long responseTime,
        int statusCode,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Track a page view (e.g., "dashboard", "reports") or UI navigation event. Of
    /// <paramref name="userAgent"/> only the device type is kept.
    /// </summary>
    Task TrackPageViewAsync(
        string page,
        string? userAgent = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Track feature usage (e.g., connector activation, report generation). <paramref name="action"/> says
    /// what was done (e.g., "enabled", "disabled", "used"); <paramref name="metadata"/> must be anonymous.
    /// </summary>
    Task TrackFeatureUsageAsync(
        string feature,
        string action,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Track system events (startup, shutdown, errors). <paramref name="message"/> must be anonymous.
    /// </summary>
    Task TrackSystemEventAsync(
        string eventType,
        string message,
        string severity = "info",
        CancellationToken cancellationToken = default
    );

    Task TrackCustomEventAsync(
        AnalyticsEvent analyticsEvent,
        CancellationToken cancellationToken = default
    );

    /// <returns>Anonymous system information</returns>
    SystemInfo GetSystemInfo();

    /// <summary>
    /// Get performance metrics for the current time period
    /// </summary>
    PerformanceMetrics GetPerformanceMetrics();

    /// <summary>
    /// Get usage statistics for the current time period
    /// </summary>
    UsageStatistics GetUsageStatistics();

    /// <summary>
    /// Check if analytics collection is enabled
    /// </summary>
    /// <returns>True if analytics collection is enabled</returns>
    bool IsAnalyticsEnabled();

    /// <returns>Analytics collection configuration</returns>
    AnalyticsCollectionConfig GetAnalyticsConfig();

    /// <param name="config">New configuration</param>
    Task UpdateAnalyticsConfigAsync(AnalyticsCollectionConfig config);

    /// <summary>
    /// Get analytics data that would be transmitted (for transparency)
    /// </summary>
    /// <returns>Current analytics data pending transmission</returns>
    Task<AnalyticsBatch?> GetPendingAnalyticsDataAsync();

    Task ClearAnalyticsDataAsync();
}
