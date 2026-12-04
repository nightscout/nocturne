import { describe, expect, it } from "vitest";
import { SettingsEvidenceConfidenceReason } from "#lib/api/index.js";
import { reasonText, spanHoursText } from "./settings-evidence-labels.svelte";

describe("reasonText", () => {
  it.each(Object.values(SettingsEvidenceConfidenceReason))("says why %s lowers the confidence and what raises it", (reason) => {
    const text = reasonText(reason);
    expect(text.why).not.toBe("");
    expect(text.why).not.toBe(reason);
    expect(text.raise).not.toBe("");
  });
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
