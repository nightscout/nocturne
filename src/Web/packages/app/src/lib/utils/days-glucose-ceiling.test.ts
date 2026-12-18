import { describe, expect, it } from "vitest";
import { daysGlucoseCeiling } from "./days-glucose-ceiling";

const day = (...readings: Array<number | null | undefined>) => ({
  entries: readings.map((mgdl) => ({ mgdl })),
});

describe("daysGlucoseCeiling", () => {
  it("pads the highest reading of every day, one ceiling for all of them", () => {
    expect(daysGlucoseCeiling([day(100, 150), day(90, 380), day(120)])).toBeCloseTo(380 * 1.05);
  });

  it("keeps the very-high cut as the floor", () => {
    expect(daysGlucoseCeiling([day(100, 150)])).toBeCloseTo(250 * 1.05);
  });

  it("skips a reading without a value", () => {
    expect(daysGlucoseCeiling([day(null, undefined, 300)])).toBeCloseTo(300 * 1.05);
  });

  it("is null for days with no readings", () => {
    expect(daysGlucoseCeiling([{ entries: null }, {}, day()])).toBeNull();
    expect(daysGlucoseCeiling([])).toBeNull();
  });
});
