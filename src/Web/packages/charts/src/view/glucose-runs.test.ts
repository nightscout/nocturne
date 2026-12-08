import { describe, expect, it } from "vitest";
import { isDrawn, markGlucoseRuns, withRunBreaks } from "./glucose-runs.js";

const minute = 60_000;
const at = (minutes: number, startsRun = false) => ({ time: new Date(minutes * minute), startsRun });

describe("markGlucoseRuns", () => {
  it("marks a reading more than the limit after the one before it, and not one exactly at it", () => {
    const marked = markGlucoseRuns([at(0), at(15), at(31), at(46)], 15);

    expect(marked.map((p) => p.startsRun)).toEqual([false, false, true, false]);
  });

  it("keeps a mark the server set", () => {
    expect(markGlucoseRuns([at(0), at(5, true)], 15).map((p) => p.startsRun)).toEqual([false, true]);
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
