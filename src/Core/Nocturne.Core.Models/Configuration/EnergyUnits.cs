namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// The units food energy is displayed in. Stored energy is always kilojoules; see
/// <see cref="Nocturne.Core.Constants.NutritionConstants"/>.
/// </summary>
public static class EnergyUnits
{
    internal static readonly HashSet<string> Allowed = UserDisplayPreferences.AllowedOf<EnergyUnitPreference>();

    /// <summary>
    /// The unit a person who follows their region is shown: kilojoules where food labels lead with
    /// them. Display languages carry no region, so an empty region format never selects kilojoules.
    /// </summary>
    public static EnergyUnitPreference OfRegion(RegionFormatPreference regionFormat) => regionFormat switch
    {
        RegionFormatPreference.EnAu or RegionFormatPreference.EnNz or RegionFormatPreference.EnZa =>
            EnergyUnitPreference.Kilojoules,
        _ => EnergyUnitPreference.Kilocalories,
    };
}

/// <summary>A region format and the energy unit a person who follows it is shown.</summary>
public sealed record RegionEnergyUnit(RegionFormatPreference RegionFormat, EnergyUnitPreference EnergyUnit);
