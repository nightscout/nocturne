import { describe, expect, it } from "vitest";
import { SensorRangeSide, WrappedUnit, type WrappedDay } from "@nocturne/api-client";
import { dataSince, readingText, storyView } from "./story-format.js";

/** A day per date from 1 January 2026, with readings from day `from`. */
function daysFrom(from: number): WrappedDay[] {
  return Array.from({ length: 337 }, (_, i) => ({
    day: i,
    date: new Date(Date.UTC(2026, 0, 1 + i)).toISOString().slice(0, 10),
    coverage: i >= from ? 0.9 : 0,
    full: false,
  }));
}

const viewFrom = (from: number) =>
  storyView({ year: 2026, unit: WrappedUnit.Mgdl, days: daysFrom(from) });

describe("dataSince", () => {
  it("names the first day with readings when the data starts after the first week", () => {
    const since = dataSince(viewFrom(306));
    expect(since?.getMonth()).toBe(10);
    expect(since?.getDate()).toBe(3);
  });

  it("says nothing when the data starts in the first week, or never", () => {
    expect(dataSince(viewFrom(6))).toBeUndefined();
    expect(dataSince(viewFrom(400))).toBeUndefined();
  });
});

describe("readingText", () => {
  it("is the value with its unit, or the word alone for a reading past the range of the sensor", () => {
    expect(readingText({ mgdl: 171 }, WrappedUnit.Mgdl)).toBe("171 mg/dL");
    const high = { mgdl: 401, outsideSensorRange: SensorRangeSide.Above };
    expect(readingText(high, WrappedUnit.Mgdl)).toBe("HIGH");
    expect(readingText(high, undefined)).toBe("HIGH");
  });
});
