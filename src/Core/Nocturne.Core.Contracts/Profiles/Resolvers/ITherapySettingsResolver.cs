namespace Nocturne.Core.Contracts.Profiles.Resolvers;

/// <summary>
/// Resolves scalar therapy settings (DIA, carb absorption rate, timezone, units)
/// from the active profile's TherapySettings record.
/// </summary>
public interface ITherapySettingsResolver
{
    /// <summary>
    /// Returns the Duration of Insulin Action in hours. Priority: ExternallyManaged DIA,
    /// then PatientInsulin primary bolus DIA, then TherapySettings DIA. Null when none sets one.
    /// </summary>
    Task<double?> GetDIAAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// The value <see cref="GetDIAAsync"/> returns, with where it comes from and the current
    /// primary bolus insulin.
    /// </summary>
    Task<Core.Models.V4.InsulinActionTime> GetActionTimeAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// Returns the carb absorption rate in grams per hour: the profile's, else the tenant's own
    /// (<see cref="V4.Repositories.IPatientRecordRepository.GetCarbAbsorptionRateAsync"/>); null when
    /// neither is set. A value of 0 or less is not set.
    /// </summary>
    Task<double?> GetCarbAbsorptionRateAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// Whether the person takes no insulin (<see cref="Core.Models.V4.TherapyType.NoInsulin"/>), so a
    /// calculation that only doses insulin does not apply to them.
    /// </summary>
    Task<bool> TakesNoInsulinAsync(CancellationToken ct = default);

    /// <summary>
    /// Returns the IANA timezone for the profile now, or null if not set.
    /// </summary>
    Task<string?> GetTimezoneAsync(string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// Returns the blood glucose units ("mg/dL" or "mmol/L") for the profile, or null if not set.
    /// </summary>
    Task<string?> GetUnitsAsync(string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// Returns true if any TherapySettings record exists for the current tenant.
    /// </summary>
    Task<bool> HasDataAsync(CancellationToken ct = default);
}
