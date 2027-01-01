using Nocturne.Core.Models.Widget;
using Nocturne.Core.Contracts.Entries;

namespace Nocturne.Core.Contracts.Analytics;

/// <summary>A caller who may read alerts, for whom the summary's alarm is read.</summary>
/// <param name="SubjectId">Whose mutes silence the alarm; null for a caller with no account.</param>
public sealed record SummaryAlarmViewer(Guid? SubjectId);

/// <summary>
/// Service interface for widget-friendly summary data aggregation.
/// Provides essential diabetes management data optimized for mobile widgets, watch faces, and other constrained displays.
/// </summary>
/// <seealso cref="ISummaryService"/>
/// <seealso cref="IEntryService"/>
public interface IWidgetSummaryService
{
    /// <summary>
    /// Gets a widget-friendly summary containing current glucose, history, IOB, COB, trackers, alarm state, and optionally predictions.
    /// For a public share it reads no trackers, alarm or predictions, no schedule, and only the IOB and COB a device reported.
    /// </summary>
    /// <param name="hours">Number of hours of history to include (0 for current reading only)</param>
    /// <param name="includePredictions">Whether to include predicted glucose values</param>
    /// <param name="alarmViewer">Null when the caller may not read alerts: the alarm is then not read, and is served as unknown.</param>
    /// <param name="readsTherapyProfile">False when the caller may not read the therapy profile: the thresholds and the status then leave out a rule whose limit is the profile's target.</param>
    /// <param name="cancellationToken">Stops the reads.</param>
    /// <returns>A summary response containing aggregated widget data</returns>
    Task<V4SummaryResponse> GetSummaryAsync(
        int hours = 0,
        bool includePredictions = false,
        SummaryAlarmViewer? alarmViewer = null,
        bool readsTherapyProfile = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The current reading of <see cref="GetSummaryAsync"/> alone, without its status and its change; null when there is none.
    /// </summary>
    Task<V4GlucoseReading?> GetCurrentReadingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The current reading of <see cref="GetSummaryAsync"/> alone, with its status and its change; null when there is none.
    /// </summary>
    /// <param name="readsTherapyProfile">As for <see cref="GetSummaryAsync"/>.</param>
    /// <param name="cancellationToken">Stops the reads.</param>
    Task<V4GlucoseReading?> GetClassifiedReadingAsync(bool readsTherapyProfile, CancellationToken cancellationToken = default);
}
