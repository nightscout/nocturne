namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// The units food energy is displayed in. Stored energy is always kilojoules; see
/// <see cref="Nocturne.Core.Constants.NutritionConstants"/>.
/// </summary>
public static class EnergyUnits
{
    internal static readonly HashSet<string> Allowed = UserDisplayPreferences.AllowedOf<EnergyUnitPreference>();

    private static readonly string Kilojoules = EnumWireNames<EnergyUnitPreference>.Of(EnergyUnitPreference.Kilojoules);
    private static readonly string Kilocalories = EnumWireNames<EnergyUnitPreference>.Of(EnergyUnitPreference.Kilocalories);

    /// <summary>
    /// Regions whose food labels lead with kilojoules. Display languages carry no region, so an
    /// empty region format never selects one.
    /// </summary>
    private static readonly HashSet<string> KilojouleRegions = new(StringComparer.Ordinal)
    {
        EnumWireNames<RegionFormatPreference>.Of(RegionFormatPreference.EnAu),
        EnumWireNames<RegionFormatPreference>.Of(RegionFormatPreference.EnNz),
        EnumWireNames<RegionFormatPreference>.Of(RegionFormatPreference.EnZa),
    };

    /// <summary>The unit to display: the unit the user chose, else the default for their region format.</summary>
    public static string Resolve(string? energyUnit, string? regionFormat) =>
        !string.IsNullOrEmpty(energyUnit) && Allowed.Contains(energyUnit)
            ? energyUnit
            : regionFormat is not null && KilojouleRegions.Contains(regionFormat)
                ? Kilojoules
                : Kilocalories;
}
