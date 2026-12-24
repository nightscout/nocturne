import { describe, expect, expectTypeOf, it } from "vitest";
import { EnergyUnitPreference, GlucoseUnitsPreference } from "@nocturne/api-client";
import { ENERGY_UNITS, type EnergyUnit } from "@nocturne/ui/energy";
import { type GlucoseUnits as UiGlucoseUnits, isGlucoseUnits } from "@nocturne/ui/glucose";

describe("the ui package mirrors of the generated preference enums", () => {
  it("holds the glucose units the server offers, and no other", () => {
    expectTypeOf<UiGlucoseUnits>().toEqualTypeOf<`${GlucoseUnitsPreference}`>();
    for (const unit of Object.values(GlucoseUnitsPreference))
      expect(isGlucoseUnits(unit)).toBe(true);
    expect(isGlucoseUnits("mgdl")).toBe(false);
  });

  it("holds the energy units the server offers, and no other", () => {
    type Offered = Exclude<`${EnergyUnitPreference}`, `${EnergyUnitPreference.FollowRegion}`>;
    expectTypeOf<EnergyUnit>().toEqualTypeOf<Offered>();
    expect([...ENERGY_UNITS, EnergyUnitPreference.FollowRegion].sort()).toEqual(
      Object.values(EnergyUnitPreference).sort()
    );
  });
});
