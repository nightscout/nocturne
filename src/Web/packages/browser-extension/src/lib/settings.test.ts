import { describe, expect, it } from "vitest";
import { DEFAULT_SETTINGS, displayFrom, settingsFrom } from "./settings";

describe("settingsFrom", () => {
  it("gives the default for a setting that is missing or not a boolean", () => {
    expect(settingsFrom(undefined)).toEqual(DEFAULT_SETTINGS);
    expect(settingsFrom({ otherNotifications: false, toolbarGlucose: "no" })).toEqual({
      ...DEFAULT_SETTINGS,
      otherNotifications: false,
    });
  });
});

describe("displayFrom", () => {
  it("follows the person's units and theme on the site", () => {
    expect(
      displayFrom({
        glucoseUnits: "mmol",
        colorTheme: "trio",
        glucoseRangePalette: "clarity",
        effectiveEnergyUnit: "kcal",
      })
    ).toEqual({
      units: "mmol",
      colorTheme: "trio",
      rangePalette: "clarity",
    });
  });

  it("shows mg/dL, as the app does, when the person has no units saved", () => {
    expect(displayFrom(undefined).units).toBe("mg/dl");
    expect(displayFrom({ glucoseUnits: "furlongs", effectiveEnergyUnit: "kcal" }).units).toBe(
      "mg/dl"
    );
  });

  it("reads a theme or palette the app does not know as the default", () => {
    expect(
      displayFrom({
        colorTheme: "neon",
        glucoseRangePalette: "rainbow",
        effectiveEnergyUnit: "kcal",
      })
    ).toMatchObject({
      colorTheme: null,
      rangePalette: null,
    });
  });
});
