import { describe, it, expect } from "vitest";
import { loneRunPoints } from "@nocturne/charts/core";
import { drawnPointAt, nearestDot } from "./trace-runs";

const MINUTE = 60_000;
const point = (minute: number, startsRun = false) => ({
  time: new Date(minute * MINUTE),
  startsRun,
});
/** The minute of the point read at `minute`, with dots whose radius covers `reach` minutes. */
const readAt = (points: ReturnType<typeof point>[], minute: number, reach = 0): number | null => {
  const dots = loneRunPoints(points, () => 0, { msPerPixel: MINUTE, radius: reach });
  const read = drawnPointAt(points, dots, minute * MINUTE, reach * MINUTE);
  return read && read.time.getTime() / MINUTE;
};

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

  it("is the dot in reach rather than the end of the line beside it", () => {
    const beside = [point(0), point(100), point(110, true)];
    const dots = [beside[2]];
    const readBeside = (minute: number, reach: number) =>
      drawnPointAt(beside, dots, minute * MINUTE, reach * MINUTE);

    expect(nearestDot(dots, 95 * MINUTE, 20 * MINUTE)).toBe(beside[2]);
    expect(nearestDot(dots, 95 * MINUTE, 10 * MINUTE)).toBeNull();
    expect(readBeside(95, 20)).toBe(beside[2]);
    expect(readBeside(95, 10)).toBe(beside[1]);
  });

  it("is always a point with a dot in a run drawn as dots", () => {
    const values = [70, 90, 60, 120];
    const points = values.map((v, i) => ({ ...point(i), v }));
    const dots = loneRunPoints(points, (p) => p.v, { msPerPixel: 4 * MINUTE, radius: 2 });
    expect(dots).toEqual([points[2], points[3]]);

    for (let minute = 0; minute <= 3; minute += 0.25)
      expect(dots).toContain(drawnPointAt(points, dots, minute * MINUTE, 8 * MINUTE));
  });

  it("joins every point of a server that marks no runs", () => {
    const unmarked = [{ time: new Date(0) }, { time: new Date(1000) }];
    expect(drawnPointAt(unmarked, [], 400, 0)).toBe(unmarked[0]);
  });
});
