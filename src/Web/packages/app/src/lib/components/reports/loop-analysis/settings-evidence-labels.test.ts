import { afterEach, describe, expect, it, vi } from "vitest";
import { SettingsEvidenceConfidenceReason, SettingsEvidenceRule } from "#lib/api/index.js";
import { reasonText, ruleText, spanHoursText } from "./settings-evidence-labels.svelte";

vi.mock("mode-watcher", () => ({
  setMode: vi.fn(),
  mode: { current: "light" },
  userPrefersMode: { current: "system" },
}));

const { applyPreferences } = await import("#lib/stores/appearance-store.svelte.js");

describe("reasonText", () => {
  it.each(Object.values(SettingsEvidenceConfidenceReason))(
    "says why %s lowers the confidence and what raises it",
    (reason) => {
      const text = reasonText(reason);
      expect(text.why).not.toBe("");
      expect(text.why).not.toBe(reason);
      expect(text.raise).not.toBe("");
    }
  );
});

describe("spanHoursText", () => {
  it.each([
    [undefined, "0 hours"],
    [3_600_000, "1 hour"],
    [5_400_000, "1.5 hours"],
    [7_200_000, "2 hours"],
  ])("writes %s milliseconds as %s", (ms, text) => {
    expect(spanHoursText(ms)).toBe(text);
  });
});

describe("ruleText", () => {
  afterEach(() => applyPreferences({ glucoseUnits: "mg/dl" }));

  it.each(Object.values(SettingsEvidenceRule))("says why %s left a candidate out", (rule) => {
    expect(ruleText(rule, {})).not.toBe("Not used");
  });

  it("writes the start range as one range in the viewer's unit", () => {
    const rules = { startLowMgdl: 70, startHighMgdl: 180 };
    expect(ruleText(SettingsEvidenceRule.StartOutOfRange, rules)).toBe(
      "Glucose was outside 70–180 mg/dL at the start"
    );
    applyPreferences({ glucoseUnits: "mmol" });
    expect(ruleText(SettingsEvidenceRule.StartOutOfRange, rules)).toBe(
      "Glucose was outside 3.9–10.0 mmol/L at the start"
    );
  });
});
