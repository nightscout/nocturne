using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// Produces forward glucose predictions from current CGM and treatment data.
/// The active prediction source is configured via <see cref="PredictionOptions"/>:
/// <see cref="PredictionSource.DeviceStatus"/> reads AID-computed predictions from the latest
/// device status upload, while <see cref="PredictionSource.OrefWasm"/> runs the oref algorithm
/// server-side through the native bindings in <c>Nocturne.Core.Oref</c>.
/// <see cref="PredictionSource.None"/> causes the endpoint to return a 404.
/// </summary>
/// <seealso cref="PredictionService"/>
public interface IPredictionService
{
    /// <summary>
    /// Returns glucose predictions based on the configured prediction source. When
    /// <paramref name="asOf"/> is set, every "now" reference inside the implementation —
    /// the response timestamp, the upper bound on glucose / treatments / device-status
    /// snapshots, the moment passed to the profile resolvers, and the time anchor handed
    /// to oref — is pinned to that instant. Used by <c>AlertReplayService</c> so a
    /// <c>predicted</c> rule can be evaluated at historical replay ticks against the
    /// state the user actually had at that tick. <c>null</c> preserves the live behavior
    /// (anchored at the implementation's <see cref="TimeProvider"/> clock).
    /// <para>
    /// <paramref name="latest"/> is the reading with a value the caller judges the forecast against, so that both are of
    /// one CGM although the primary may fall silent between the two reads. Without it the forecast itself asks whether
    /// the primary sends. A forecast read from a loop ignores it.
    /// </para>
    /// </summary>
    /// <exception cref="NoForecastToGiveException">Thrown when no prediction can be produced: no recent glucose reading or device status data, the oref library is unavailable, or the glucose status cannot be calculated. No substitute curve is returned.</exception>
    /// <exception cref="NoForecastException">Thrown when the profile does not set the insulin action time, the sensitivity or the target range.</exception>
    Task<GlucosePredictionResponse> GetPredictionsAsync(
        string? profileId = null,
        DateTimeOffset? asOf = null,
        SensorGlucose? latest = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets <see cref="GlucosePredictionResponse.IsEstimate"/> of a live <paramref name="forecast"/> this source gave,
    /// for a caller that shows it. Apart from the forecast, so an alert that reads one waits for no read it does not use.
    /// </summary>
    Task MarkEstimateAsync(GlucosePredictionResponse forecast, CancellationToken cancellationToken = default);

    /// <summary>
    /// The therapy setting whose absence refuses every forecast now, with no forecast run; null when
    /// none is missing or the source never refuses for a setting. A forecast can still fail for
    /// another reason, such as too few readings.
    /// </summary>
    Task<MissingTherapySetting?> MissingSettingAsync(CancellationToken cancellationToken = default);
}
