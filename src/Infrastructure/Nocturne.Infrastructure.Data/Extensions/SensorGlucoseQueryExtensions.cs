using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Query forms of <see cref="SensorGlucoseQualityRules"/>, applied in SQL before a limit.</summary>
public static class SensorGlucoseQueryExtensions
{
    /// <summary>Query form of <see cref="SensorGlucoseQualityRules.IsTrusted"/>.</summary>
    public static IQueryable<SensorGlucoseEntity> Trusted(this IQueryable<SensorGlucoseEntity> query) =>
        query.Where(e => e.Quality == null || e.Quality != SensorGlucoseQualityRules.InvalidStored);

    /// <summary>
    /// Query form of <see cref="SensorGlucoseQualityRules.CountsInStatistics"/>, which every statistics
    /// read of sensor glucose goes through: the readings with a usable value outside every span of <paramref name="exclusions"/>.
    /// </summary>
    public static IQueryable<SensorGlucoseEntity> CountedInStatistics(
        this IQueryable<SensorGlucoseEntity> query, StatisticsExclusions exclusions) =>
        exclusions.Apply(query.WithUsableValue());

    /// <summary>
    /// The canonical stream's readings plus the untrusted ones of any stream, and every deleted one: the
    /// rows a history feed delivers as deleted, so a sync client drops a value it holds from before the
    /// reading turned untrusted, although another stream now owns its bucket.
    /// </summary>
    public static IQueryable<SensorGlucoseEntity> CanonicalOrDeliveredAsDeleted(this IQueryable<SensorGlucoseEntity> query) =>
        query.Where(e => e.DeletedAt != null || !e.IsSecondaryStream || e.Quality == SensorGlucoseQualityRules.InvalidStored);

    /// <summary>Query form of <see cref="SensorGlucoseQualityRules.HasUsableValue"/>.</summary>
    public static IQueryable<SensorGlucoseEntity> WithUsableValue(this IQueryable<SensorGlucoseEntity> query) =>
        query.Where(e => e.Mgdl > 0 && e.Mgdl <= ValueLimits.GlucoseMgdl).Trusted();
}
