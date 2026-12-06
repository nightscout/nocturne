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
    /// read of sensor glucose goes through.
    /// </summary>
    public static IQueryable<SensorGlucoseEntity> CountedInStatistics(this IQueryable<SensorGlucoseEntity> query) =>
        query.Trusted();

    /// <summary>Query form of <see cref="SensorGlucoseQualityRules.HasUsableValue"/>.</summary>
    public static IQueryable<SensorGlucoseEntity> WithUsableValue(this IQueryable<SensorGlucoseEntity> query) =>
        query.Where(e => e.Mgdl > 0).Trusted();
}
