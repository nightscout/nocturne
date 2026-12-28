import { describe, expect, it } from "vitest";
import { followsHole } from "./glucose-cadence";

const steps = (from: number, step: number, count: number) =>
  Array.from({ length: count }, (_, i) => from + i * step);

/** The indexes of the readings after a hole, for readings at these minutes. */
const holesIn = (...minutes: number[]) =>
  followsHole(minutes.map((m) => m * 60_000)).flatMap((hole, i) => (hole ? [i] : []));

// The series of the server's `GlucoseGapsTests`, with the same answers.
describe("followsHole", () => {
  it("finds none in no reading or one", () => {
    expect(holesIn()).toEqual([]);
    expect(holesIn(0)).toEqual([]);
  });

  it("finds a hole of more than three cadences, and not one of exactly three", () => {
    expect(holesIn(0, 5, 10, 15, 20, 35.5, 40, 45)).toEqual([5]);
    expect(holesIn(0, 5, 10, 15, 20, 35, 40, 45)).toEqual([]);
  });

  it("judges each stream by its own cadence", () => {
    expect(holesIn(0, 5, 10, 15, 20, 25, 40)).toEqual([]);
    expect(holesIn(0, 1, 2, 3, 4, 5, 9)).toEqual([6]);
  });

  it("finds a hole among 15-minute readings after 1-minute ones, and not the switch", () => {
    const switched = [...steps(0, 1, 60), ...steps(74, 15, 8)];

    expect(holesIn(...switched)).toEqual([]);
    expect(holesIn(...switched, ...steps(74 + 7 * 15 + 60, 15, 4))).toEqual([68]);
  });

  it("judges each side of a switch from 1 to 5 minutes by its own cadence", () => {
    expect(holesIn(...steps(0, 1, 30), ...steps(34, 5, 20))).toEqual([]);
    expect(holesIn(...steps(0, 1, 30), ...steps(34, 5, 10), ...steps(109, 5, 10))).toEqual([40]);
    expect(holesIn(...steps(0, 1, 15), ...steps(19, 1, 15), ...steps(38, 5, 10))).toEqual([15]);
  });
});
