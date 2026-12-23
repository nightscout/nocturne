import { describe, expect, it } from "vitest";
import {
  glucoseMarks,
  isDrawn,
  loneRunPoints,
  markGlucoseRuns,
  pointsFit,
  withRunBreaks,
} from "./glucose-runs.js";

const minute = 60_000;
const at = (minutes: number, startsRun = false) => ({
  time: new Date(minutes * minute),
  startsRun,
});

describe("markGlucoseRuns", () => {
  it("marks a reading more than the limit after the one before it, and not one exactly at it", () => {
    const marked = markGlucoseRuns([at(0), at(15), at(31), at(46)], 15);

    expect(marked.map((p) => p.startsRun)).toEqual([false, false, true, false]);
  });

  it("keeps a mark the server set", () => {
    expect(markGlucoseRuns([at(0), at(5, true)], 15).map((p) => p.startsRun)).toEqual([
      false,
      true,
    ]);
  });

  it("marks nothing without a limit", () => {
    expect(markGlucoseRuns([at(0), at(500)], 0).map((p) => p.startsRun)).toEqual([false, false]);
  });
});

describe("withRunBreaks", () => {
  it("puts one break before each reading that starts a run, but none before the first", () => {
    const drawn = withRunBreaks([at(0, true), at(5), at(60, true), at(65)]);

    expect(drawn.map((p) => isDrawn(p))).toEqual([true, true, false, true, true]);
    expect(drawn[2].time).toEqual(drawn[3].time);
  });
});

describe("loneRunPoints", () => {
  it("keeps each reading that is a run of its own, first and last included", () => {
    const points = [at(0), at(60, true), at(120, true), at(125), at(240, true)];

    expect(loneRunPoints(points).map((p) => p.time.getTime() / minute)).toEqual([0, 60, 240]);
  });

  it("keeps the last reading of a run too short for a line", () => {
    const [first, resent] = [at(60, true), at(60)];
    const points = [at(0), at(5), first, resent, at(120, true), at(120.5), at(180, true), at(181)];

    const lone = loneRunPoints(points);

    expect(lone).toEqual([resent, points[5]]);
    expect(lone[0]).toBe(resent);
  });

  it("keeps a series of one reading", () => {
    expect(loneRunPoints([at(0)])).toHaveLength(1);
  });

  it("keeps no reading of a line with no run start", () => {
    expect(loneRunPoints([at(0), at(5), at(10)])).toEqual([]);
  });
});

describe("glucoseMarks", () => {
  const points = [at(0), at(5), at(60, true)];

  it("breaks the line and shows only the lone runs while points are hidden", () => {
    const { line, dots } = glucoseMarks(points, false);
    expect(line.map(isDrawn)).toEqual([true, true, false, true]);
    expect(dots).toEqual([points[2]]);
  });

  it("shows every reading while points are shown", () => {
    expect(glucoseMarks(points, true).dots).toEqual(points);
  });

  it("has room for points under one for every two pixels", () => {
    expect([pointsFit(49, 100), pointsFit(50, 100), pointsFit(1, 0)]).toEqual([true, false, false]);
  });
});
