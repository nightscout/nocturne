import { curveMonotoneX } from "d3";
import { describe, expect, it } from "vitest";
import { glucoseLinePath } from "./static-marks.js";

const reading = (minute: number, startsRun = false) => ({
  time: new Date(minute * 60_000),
  sgv: 100 + minute,
  startsRun,
});
const draw = (readings: ReturnType<typeof reading>[]) =>
  glucoseLinePath(
    readings,
    (d) => d.time.getTime() / 60_000,
    (sgv) => sgv,
    curveMonotoneX
  );
const subpaths = (path: string) => (path.match(/M/g) ?? []).length;

describe("glucoseLinePath", () => {
  it("draws one subpath through readings with no run start", () => {
    expect(subpaths(draw([reading(0), reading(5), reading(10), reading(15)]))).toBe(1);
  });

  it("starts a second subpath at a reading that starts a run, and joins nothing across it", () => {
    const path = draw([reading(0), reading(5), reading(60, true), reading(65)]);

    expect(subpaths(path)).toBe(2);
    const [, first, second] = path.split("M");
    expect(first).not.toContain("160");
    expect(second.startsWith("60,160")).toBe(true);
  });
});
