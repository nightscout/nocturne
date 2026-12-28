import { describe, it, expect } from "vitest";
import { BasalDeliveryOrigin } from "../enums.js";
import { basalLayers, isBasalAdjusted } from "./basal-presentation";

describe("isBasalAdjusted", () => {
  it("reports a rate that departs from a known schedule", () => {
    expect(isBasalAdjusted(BasalDeliveryOrigin.Algorithm, 0.65, 0.9)).toBe(true);
  });

  it("does not report a rate that matches its schedule", () => {
    expect(isBasalAdjusted(BasalDeliveryOrigin.Manual, 0.9, 0.9)).toBe(false);
  });

  // Where no schedule covers the time, the server sends a null scheduledRate.
  // Comparing a number against null is always unequal, which would paint every
  // algorithm basal as a deviation and render a blank "Scheduled" row beside it.
  it("does not treat an unknown schedule as a deviation", () => {
    expect(isBasalAdjusted(BasalDeliveryOrigin.Algorithm, 0.65, null)).toBe(false);
    expect(isBasalAdjusted(BasalDeliveryOrigin.Manual, 0.65, undefined)).toBe(false);
  });

  it("applies to temp basals and not to the schedule or a suspension", () => {
    for (const origin of [
      BasalDeliveryOrigin.Scheduled,
      BasalDeliveryOrigin.Suspended,
      BasalDeliveryOrigin.Inferred,
    ]) {
      expect(isBasalAdjusted(origin, 0.65, 0.9), origin).toBe(false);
    }
  });
});

describe("basalLayers", () => {
  const fillColor = "var(--insulin-extended-bolus)";

  it("stacks an extended bolus on the schedule under it", () => {
    expect(basalLayers({ rate: 2.5, scheduledRate: 1, extendedBolusRate: 1.5, fillColor })).toEqual(
      [
        { from: 0, to: 1, fillColor: "var(--insulin-basal)" },
        { from: 1, to: 2.5, fillColor },
      ]
    );
  });

  it("draws every other rate whole, in the colour the server gave", () => {
    const whole = [{ from: 0, to: 2.5, fillColor: "blue" }];
    expect(basalLayers({ rate: 2.5, scheduledRate: 1, fillColor: "blue" })).toEqual(whole);
    expect(basalLayers({ rate: 2.5, fillColor: "blue" })).toEqual(whole);
    expect(basalLayers({ rate: 0, scheduledRate: 1, fillColor })).toEqual([]);
    expect(basalLayers({ fillColor })).toEqual([]);
  });
});
