import { describe, expect, it } from "vitest";
import {
  dotScale,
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

describe("dotScale", () => {
  it("gives the time a pixel covers from dates and from milliseconds", () => {
    expect(dotScale(new Date(0), new Date(1000 * minute), 500, 3)).toEqual({
      msPerPixel: 2 * minute,
      radius: 3,
    });
    expect(dotScale(0, 1000 * minute, 500, 3).msPerPixel).toBe(2 * minute);
  });

  it.each([0, -20])("covers no time at a width of %i", (width) => {
    expect(dotScale(0, 1000, width, 3).msPerPixel).toBe(0);
  });
});

describe("loneRunPoints", () => {
  const reading = (minutes: number, sgv = 100, startsRun = false) => ({
    ...at(minutes, startsRun),
    sgv,
  });
  type Reading = ReturnType<typeof reading>;
  /** The readings with a dot of 3 pixels radius on `hours` drawn 1000 pixels wide. */
  const dotted = (points: Reading[], hours: number, width = 1000) =>
    loneRunPoints(points, (p) => p.sgv, dotScale(0, hours * 60 * minute, width, 3));
  const minutesOf = (points: Reading[]) => points.map((p) => p.time.getTime() / minute);

  it("keeps each reading that is a run of its own, first and last included", () => {
    const points = [
      reading(0),
      reading(60, 100, true),
      reading(120, 100, true),
      reading(150),
      reading(240, 100, true),
    ];

    expect(minutesOf(dotted(points, 24))).toEqual([0, 60, 240]);
  });

  it("keeps two readings five minutes apart at 24 hours, and none of them zoomed in", () => {
    const points = [reading(0), reading(30), reading(60, 65, true), reading(65, 80)];

    expect(dotted(points, 24)).toEqual([points[2], points[3]]);
    expect(dotted(points, 3)).toEqual([]);
  });

  it("keeps no reading of a run exactly as long as a dot is wide", () => {
    const points = [reading(0), reading(6)];
    const scale = (msPerPixel: number) => ({ msPerPixel, radius: 3 });

    expect(loneRunPoints(points, (p) => p.sgv, scale(minute))).toEqual([]);
    expect(loneRunPoints(points, (p) => p.sgv, scale(minute + 1))).toHaveLength(2);
  });

  it("keeps the last of the readings at one time", () => {
    const [first, resent] = [reading(60, 100, true), reading(60, 110)];

    const lone = dotted([reading(0), reading(30), first, resent], 24);

    expect(lone).toHaveLength(1);
    expect(lone[0]).toBe(resent);
  });

  it("keeps only the readings at a single time while the plot has no width", () => {
    const points = [reading(0), reading(1), reading(60, 100, true), reading(120, 100, true)];

    expect(minutesOf(dotted(points, 24, 0))).toEqual([60, 120]);
  });

  it("keeps the lowest and the highest of the readings within one pixel, in order of time", () => {
    const points = [reading(1, 90), reading(2, 140), reading(3, 55), reading(4, 80)];

    expect(minutesOf(dotted(points, 24 * 7))).toEqual([2, 3]);
  });

  it("keeps at most two readings for each pixel however many short runs there are", () => {
    const year = 365 * 24;
    const points = Array.from({ length: year }, (_, hour) => [
      reading(hour * 60, 100 + (hour % 50), true),
      reading(hour * 60 + 1, 60 + (hour % 7)),
    ]).flat();

    const lone = dotted(points, year);

    expect(lone.length).toBeGreaterThan(1000);
    expect(lone.length).toBeLessThanOrEqual(2000);
  });

  it("keeps a series of one reading", () => {
    expect(dotted([reading(0)], 24)).toHaveLength(1);
  });

  it("keeps no reading of a line with no run start", () => {
    expect(dotted([reading(0), reading(5), reading(10)], 24)).toEqual([]);
  });
});

describe("pointsFit", () => {
  it("has room for points under one for every two pixels", () => {
    expect([pointsFit(49, 100), pointsFit(50, 100), pointsFit(1, 0)]).toEqual([true, false, false]);
  });
});
