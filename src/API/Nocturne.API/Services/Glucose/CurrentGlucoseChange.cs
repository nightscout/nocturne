using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// The change served with a current reading, on every surface: the <c>bgnow</c> change over 5 minutes
/// (<see cref="DirectionService.CalculateBucketDelta"/>) in mg/dL, over the readings of its stream and uploader
/// (<see cref="RecentReadings.Of"/>) of the last <see cref="ReadingTrend.MaxGap"/>.
/// </summary>
/// <remarks>
/// The <see cref="SensorGlucose.Delta"/> a reading carries is its uploader's figure, over an interval and a gap the
/// uploader chose, so it is never served as the change.
/// </remarks>
internal static class CurrentGlucoseChange
{
    /// <summary>
    /// The change of <paramref name="latest"/>. Null when no reading within the gap gives one, when the reading is an
    /// error code, or when the stream cannot be read, so the reading is served without its change rather than not at all.
    /// </summary>
    public static async Task<double?> ForAsync(
        SensorGlucose latest, ICanonicalGlucoseService canonical, ILogger logger, CancellationToken ct)
    {
        try
        {
            var series = RecentReadings.Of(
                latest, await canonical.GetStreamSeriesAsync(latest, latest.Timestamp - ReadingTrend.MaxGap, ct));
            var buckets = DirectionService.BuildBuckets(
                series.Select(p => new Entry { Mills = p.At.ToMills(), Mgdl = (double)p.Mgdl }));

            // An error-code reading is not in its bucket's valid readings, so a change would end at an older one.
            return buckets[0].Last?.Mills == latest.Mills
                ? DirectionService.CalculateBucketDelta(buckets, GlucoseUnitDefaults.MgDl)?.Info.Mgdl
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Error calculating the change of the current glucose reading");
            return null;
        }
    }
}
