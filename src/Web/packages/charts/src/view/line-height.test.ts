import { describe, expect, it } from "vitest";
import { lineHeightAt } from "./line-height.js";

const MINUTE = 60_000;
const reading = (minutes: number, sgv: number, startsRun = false) => ({
  time: new Date(minutes * MINUTE),
  sgv,
  startsRun,
});

describe("lineHeightAt", () => {
  it("follows the curve between two readings, not the straight line", () => {
    const line = [reading(0, 400), reading(15, 400), reading(30, 250), reading(45, 250)];

    expect(lineHeightAt(line, 18.75 * MINUTE)).toBeCloseTo(376.5625);
    expect(lineHeightAt(line, 22.5 * MINUTE)).toBeCloseTo(325);
  });

  it("bends for a reading on one side only", () => {
    const before = [reading(0, 400), reading(15, 400), reading(30, 250)];
    const after = [reading(15, 400), reading(30, 250), reading(45, 250)];

    expect(lineHeightAt(before, 22.5 * MINUTE)).toBeCloseTo(353.125);
    expect(lineHeightAt(after, 22.5 * MINUTE)).toBeCloseTo(296.875);
    expect(lineHeightAt([reading(15, 400, true), ...after.slice(1)], 22.5 * MINUTE)).toBeCloseTo(
      296.875
    );
  });

  it("is straight in a run of two readings, whatever the runs beside it hold", () => {
    const pair = [reading(60, 400, true), reading(75, 250)];
    const among = [reading(0, 100), ...pair, reading(200, 40, true)];

    expect(lineHeightAt(pair, 63.75 * MINUTE)).toBeCloseTo(362.5);
    expect(lineHeightAt(among, 63.75 * MINUTE)).toBeCloseTo(362.5);
  });

  it("is a reading's own value at its time", () => {
    expect(
      lineHeightAt([reading(0, 100), reading(5, 180), reading(10, 90)], 5 * MINUTE)
    ).toBeCloseTo(180);
  });

  it("reads the curve between its own two readings when a third repeats the second's time", () => {
    const line = [reading(0, 400), reading(15, 400), reading(30, 250), reading(30, 90)];

    expect(lineHeightAt(line, 22.5 * MINUTE)).toBeCloseTo(362.5);
  });

  it("is null where no line is drawn", () => {
    const line = [reading(0, 400), reading(5, 380), reading(60, 300, true)];

    expect(lineHeightAt([], 0)).toBeNull();
    expect(lineHeightAt(line, -1 * MINUTE)).toBeNull();
    expect(lineHeightAt(line, 30 * MINUTE)).toBeNull();
    expect(lineHeightAt(line, 61 * MINUTE)).toBeNull();
  });

  it("never leaves the range of the two readings it is between", () => {
    const line = Array.from({ length: 200 }, (_, i) =>
      reading(i * 5 + ((i * 7) % 4), 40 + ((i * i * 37) % 361))
    );

    for (let i = 1; i < line.length; i++) {
      const [from, to] = [line[i - 1], line[i]];
      for (const share of [0.1, 0.3, 0.5, 0.7, 0.9]) {
        const mills = from.time.getTime() + share * (to.time.getTime() - from.time.getTime());
        const height = lineHeightAt(line, mills)!;
        expect(height).toBeGreaterThanOrEqual(Math.min(from.sgv, to.sgv) - 1e-9);
        expect(height).toBeLessThanOrEqual(Math.max(from.sgv, to.sgv) + 1e-9);
      }
    }
  });
});
