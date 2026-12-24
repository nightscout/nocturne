import { describe, it, expect } from "vitest";
import { drawnPointAt, nearestDot, tracePoints } from "./trace-runs";

const MINUTE = 60_000;
const point = (minute: number, startsRun = false) => ({
  time: new Date(minute * MINUTE),
  startsRun,
});
const readAt = (points: ReturnType<typeof point>[], minute: number, reach = 0): number | null => {
  const read = drawnPointAt(points, minute * MINUTE, reach * MINUTE);
  return read && read.time.getTime() / MINUTE;
};

it("reads the average, the low and the high of a bucket each from its own field", () => {
  expect(tracePoints([{ mills: 5 * MINUTE, average: 120, min: 100, max: 145 }])).toMatchObject([
    { t: 300_000, v: 120, low: 100, high: 145 },
  ]);
});

describe("the point to read at a time", () => {
  const runs = [point(0), point(100), point(500, true), point(600)];

  it("is the nearer end of the segment drawn there, however long the segment", () => {
    expect(readAt(runs, 40)).toBe(0);
    expect(readAt(runs, 60)).toBe(100);
    expect(readAt(runs, 560)).toBe(600);
  });

  it("is nothing between two runs, before the first point and after the last", () => {
    expect(readAt(runs, 101, 50)).toBeNull();
    expect(readAt(runs, 499, 50)).toBeNull();
    expect(readAt(runs, -1, 50)).toBeNull();
    expect(readAt(runs, 601, 50)).toBeNull();
  });

  it("is a point that is a run of its own only as far as its dot reaches", () => {
    const lone = [point(0), point(100), point(500, true)];
    expect(readAt(lone, 490, 10)).toBe(500);
    expect(readAt(lone, 510, 10)).toBe(500);
    expect(readAt(lone, 489, 10)).toBeNull();
  });

  it("is the nearest of the dots in reach", () => {
    const dots = [point(0), point(20, true), point(40, true)];
    expect(readAt(dots, 29, 50)).toBe(20);
    expect(readAt(dots, 31, 50)).toBe(40);
  });

  it("is a dot in reach even beside a line, and never a point of the line", () => {
    const beside = [point(0), point(100), point(110, true)];
    const dotAt = (minute: number, reach: number) =>
      nearestDot(beside, minute * MINUTE, reach * MINUTE)?.time.getTime();

    expect(dotAt(95, 20)).toBe(110 * MINUTE);
    expect(dotAt(95, 10)).toBeUndefined();
  });

  it("joins every point of a server that marks no runs", () => {
    const unmarked = [{ time: new Date(0) }, { time: new Date(1000) }];
    expect(drawnPointAt(unmarked, 400, 0)).toBe(unmarked[0]);
  });
});
