import { describe, it, expect } from "vitest";
import { closeRoundedEnds, stepRuns } from "./step-runs";

const minute = 60_000;
const span = (startMills: number, endMills: number, rate = 1) => ({ startMills, endMills, rate });
const points = (spans: ReturnType<typeof span>[]) => stepRuns(spans, (s) => ({ v: s.rate }));

describe("step runs", () => {
  it("draws spans that touch as one stretch that ends at the last end", () => {
    expect(points([span(0, 10, 1), span(10, 20, 2)])).toEqual([
      { t: 0, v: 1 },
      { t: 10, v: 2 },
      { t: 20, v: 2 },
    ]);
  });

  it("ends a stretch at the end of its span when the next one starts later", () => {
    expect(points([span(0, 10, 1), span(15, 20, 2)])).toEqual([
      { t: 0, v: 1 },
      { t: 10, v: 1 },
      { t: 10, v: 1, isBreak: true },
      { t: 15, v: 2 },
      { t: 20, v: 2 },
    ]);
  });

  it("draws nothing without spans", () => {
    expect(points([])).toEqual([]);
  });
});

describe("rounded ends", () => {
  it("closes up to a minute before the next start, and nothing longer", () => {
    const closed = [span(0, 10 * minute), span(11 * minute, 20 * minute)];
    expect(closeRoundedEnds(closed).map((s) => s.endMills)).toEqual([11 * minute, 20 * minute]);

    const open = [span(0, 10 * minute), span(11 * minute + 1, 20 * minute)];
    expect(closeRoundedEnds(open)).toEqual(open);
  });

  it("leaves an end past the next start as it is", () => {
    const overlapping = [span(0, 12 * minute), span(11 * minute, 20 * minute)];
    expect(closeRoundedEnds(overlapping)).toEqual(overlapping);
  });
});
