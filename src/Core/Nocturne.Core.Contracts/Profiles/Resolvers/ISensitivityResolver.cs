namespace Nocturne.Core.Contracts.Profiles.Resolvers;

/// <summary>
/// Resolves the insulin sensitivity factor (mg/dL per U) at a given point in time,
/// accounting for profile switches and CircadianPercentageProfile adjustments.
/// </summary>
public interface ISensitivityResolver
{
    /// <summary>
    /// Returns the effective ISF at the given time, applying inverse CCP percentage scaling when
    /// active; null when no schedule gives a value at that time. A value of 0 or less is not set.
    /// </summary>
    Task<double?> FindSensitivityAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// Returns the current effective ISF as a percentage of the schedule baseline.
    /// 100 means "at baseline"; values below 100 indicate the active CCP makes the
    /// pump more aggressive (lower ISF, more insulin per mg/dL); values above 100
    /// indicate it eases off. Returns <c>null</c> when no profile activation is in force; a stored
    /// percentage is read through <see cref="CircadianAdjustment.Percentage"/>.
    /// </summary>
    Task<double?> GetCurrentSensitivityPercentAsync(CancellationToken ct = default);
}
