using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>A stored compression low, and whether the sensor showed LOW for its lowest glucose, so its value is a stand-in.</summary>
public sealed record CompressionLowRead(CompressionLowSuggestionEntity Suggestion, bool LowestIsBelowSensorRange)
{
    public SensorRangeSide? LowestOutsideSensorRange => LowestIsBelowSensorRange ? SensorRangeSide.Below : null;
}

public static class CompressionLowQueryExtensions
{
    private const string Below = nameof(SensorRangeSide.Below);

    /// <summary>
    /// Each compression low with whether its lowest glucose is a stand-in, by the rule of
    /// <see cref="SensorRangeSideExtensions.SideAt"/> over the trusted readings of its period.
    /// A suggestion does not name its sensor, so a second sensor that showed LOW with the same value counts too.
    /// </summary>
    public static IQueryable<CompressionLowRead> WithLowestSide(
        this IQueryable<CompressionLowSuggestionEntity> lows, NocturneDbContext db) =>
        lows.Select(s => new CompressionLowRead(
            s,
            db.SensorGlucose.Trusted().Any(r =>
                r.OutsideSensorRange == Below && r.Mgdl == s.LowestGlucose
                && r.Timestamp >= DateTime.UnixEpoch.AddSeconds(s.StartMills / 1000.0)
                && r.Timestamp <= DateTime.UnixEpoch.AddSeconds(s.EndMills / 1000.0))));
}
