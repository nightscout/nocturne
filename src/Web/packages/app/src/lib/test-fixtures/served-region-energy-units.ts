import {
  EnergyUnitPreference,
  RegionFormatPreference,
  type RegionEnergyUnit,
} from "@nocturne/api-client";

/** Some of the energy units the API serves for the region formats. */
export const servedRegionEnergyUnits: RegionEnergyUnit[] = [
  {
    regionFormat: RegionFormatPreference.FollowLanguage,
    energyUnit: EnergyUnitPreference.Kilocalories,
  },
  { regionFormat: RegionFormatPreference.EnGb, energyUnit: EnergyUnitPreference.Kilocalories },
  { regionFormat: RegionFormatPreference.EnAu, energyUnit: EnergyUnitPreference.Kilojoules },
];
