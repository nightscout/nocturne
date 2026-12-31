import { describe, expect, it } from "vitest";
import { SensorRangeSide } from "@nocturne/api-client";
import { rangeSideOf, shownGlucose, shownTrend } from "./shown-glucose.svelte.js";

describe("shownGlucose", () => {
  it.each([
    [SensorRangeSide.Below, 39, "LOW"],
    [SensorRangeSide.Above, 401, "HIGH"],
  ])("is the word the CGM shows for a reading %s its range", (side, mgdl, word) => {
    expect(shownGlucose(mgdl, side, "mg/dl")).toBe(word);
    expect(shownGlucose(mgdl, side, "mmol")).toBe(word);
  });

  it.each([undefined, null])(
    "is the number, whatever it is, when the source said nothing",
    (side) => {
      expect(shownGlucose(39, side, "mg/dl")).toBe("39");
      expect(shownGlucose(401, side, "mmol")).toBe("22.3");
    }
  );
});

describe("rangeSideOf", () => {
  it("reads a side in any case and nothing else", () => {
    expect(rangeSideOf("Below")).toBe(SensorRangeSide.Below);
    expect(rangeSideOf("ABOVE")).toBe(SensorRangeSide.Above);
    for (const text of [undefined, null, "", "high", "0"])
      expect(rangeSideOf(text)).toBeUndefined();
  });
});

describe("shownTrend", () => {
  const reading = { value: 120, direction: "SingleUp", bgDelta: 5 };

  it("is the direction and the change of a current reading", () => {
    expect(shownTrend(reading, false)).toEqual({ direction: "SingleUp", change: 5 });
  });

  it("is none for an old reading and for no reading", () => {
    expect(shownTrend(reading, true)).toBeNull();
    expect(shownTrend({ ...reading, value: null }, false)).toBeNull();
  });

  it("keeps the change where a flat arrow would be wrong", () => {
    expect(
      shownTrend(
        { ...reading, direction: "Flat", outsideSensorRange: SensorRangeSide.Above },
        false
      )
    ).toEqual({ direction: null, change: 5 });
  });
});
