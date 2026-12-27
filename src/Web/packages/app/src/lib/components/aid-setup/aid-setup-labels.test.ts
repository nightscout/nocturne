import { readFileSync } from "node:fs";
import { afterEach, describe, expect, it, vi } from "vitest";
import { AidConfigurationPart } from "#lib/api/index.js";
import {
  aidChangeLabel,
  aidPartLabel,
  aidSettings,
  aidValueNames,
  aidValueText,
} from "./aid-setup-labels.svelte.js";

// The store has no node build.
const glucoseUnits = vi.hoisted(() => ({ current: "mg/dl" }));
vi.mock("#lib/stores/appearance-store.svelte.js", () => ({
  glucoseUnits,
  carbRatioFormat: { current: "1:x" },
  regionFormat: { current: "language" },
  timeFormat: { current: "12" },
  preferredLanguage: { current: "en-US" },
}));

const SERVICES = "../../../../../../../API/Nocturne.API/Services/AidConfigurations";
const quoted = (file: string, pattern: RegExp) =>
  [...readFileSync(new URL(`${SERVICES}/${file}`, import.meta.url), "utf8").matchAll(pattern)].map(
    ([, name]) => name
  );

describe("AAPS setup labels", () => {
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it("label every setting that the API keeps, and no other", () => {
    const kept = quoted("AapsTherapyPreferences.cs", /^\s+"([^"]+)",$/gm);
    expect(kept.length).toBeGreaterThan(50);
    expect(Object.keys(aidSettings()).toSorted()).toEqual(kept.toSorted());
  });

  it("name every plugin that the API names", () => {
    const named = quoted("AapsVocabulary.cs", /\] = "(\w+Plugin)"/g);
    expect(named).toHaveLength(10);
    expect(Object.keys(aidValueNames())).toEqual(expect.arrayContaining(named));
  });

  it("label every part", () => {
    for (const part of Object.values(AidConfigurationPart))
      if (part !== AidConfigurationPart.Setting) expect(aidPartLabel(part)).not.toBe("");
  });

  it.each([
    ["treatmentssafety_maxbolus", 7.5, "7.5 U"],
    ["openapsma_max_basal", 2, "2 U/h"],
    ["treatmentssafety_maxcarbs", 48, "48 g"],
    ["smbinterval", 3, "3 min"],
    ["absorption_cutoff", 6, "6 h"],
    ["DynISFAdjust", 90, "90%"],
    ["pp_ISF_weight", 0.0005, "0.0005"],
    ["lgsThreshold", 72.0728, "72 mg/dL"],
    ["openaps_smb_min_5m_carbimpact", 8, "8 mg/dL per 5 min"],
    ["use_smb", true, "On"],
    ["use_smb", false, "Off"],
    ["age", "resistantadult", "Insulin-resistant adult"],
    ["active_plugin_calibration", "NewPlugin", "NewPlugin"],
  ])("write %s %s as %s", (setting, value, text) => {
    expect(aidValueText(value, setting)).toBe(text);
  });

  it.each([
    ["lgsThreshold", 72.0728, "4.0 mmol/L"],
    ["openapsama_smb_delivery_ratio_bg_range", 36.0364, "2.0 mmol/L"],
  ])("write %s in the viewer's unit", (setting, value, text) => {
    glucoseUnits.current = "mmol";
    expect(aidValueText(value, setting)).toBe(text);
  });

  it("fall back to the name AAPS sent", () => {
    expect(aidChangeLabel({ part: AidConfigurationPart.Setting, setting: "new_key" })).toBe(
      "new_key"
    );
    expect(aidChangeLabel({ part: AidConfigurationPart.Pump })).toBe("Pump");
  });
});
