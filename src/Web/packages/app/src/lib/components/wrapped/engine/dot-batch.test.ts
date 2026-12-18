import { describe, expect, it } from "vitest";
import {
  ALPHA_STEPS,
  COLOUR_STEPS,
  DotBatches,
  colourAt,
  flightColours,
  settleAt,
} from "./dot-batch.js";
import { FADE_MS, FLIGHT_MS, type DotState, type Flight } from "./field.js";

const state = (c: [number, number, number]): DotState => ({ x: 0, y: 0, r: 1, c, a: 1 });
const flight = (delay: number, c: [number, number, number] = [255, 255, 255]): Flight => ({
  from: state([0, 0, 0]),
  to: state(c),
  cx: 0,
  cy: 0,
  delay,
  sky: false,
});

describe("a field at rest", () => {
  it("rests when its last dot lands", () => {
    expect(settleAt([flight(0), flight(400), flight(120)], "fly")).toBe(400 + FLIGHT_MS);
    expect(settleAt([flight(0)], "fade")).toBe(FADE_MS);
  });

  it("keeps one string per colour", () => {
    const table = flightColours([flight(0, [1, 2, 3]), flight(0, [4, 5, 6]), flight(0, [1, 2, 3])]);
    const resting = [0, 1, 2].map((i) => table.colours[colourAt(table, i, 1)]);
    expect(resting).toEqual(["rgb(1 2 3)", "rgb(4 5 6)", "rgb(1 2 3)"]);
    expect(new Set(table.colours).size).toBe(table.colours.length);
  });

  it("moves a flying dot's colour on in steps from its old colour to its new one", () => {
    const table = flightColours([flight(0, [160, 80, 0])]);
    expect(table.colours[colourAt(table, 0, 0)]).toBe("rgb(0 0 0)");
    expect(table.colours[colourAt(table, 0, 0.5)]).toBe("rgb(80 40 0)");
    expect(table.colours[colourAt(table, 0, 1)]).toBe("rgb(160 80 0)");
    expect(table.colours[colourAt(table, 0, 0.49 / COLOUR_STEPS)]).toBe("rgb(0 0 0)");
  });

  it("draws one group per colour and alpha step, and leaves out dots too faint to see", () => {
    const batches = new DotBatches();
    batches.reset(2);
    batches.add(0, 1, 1, 1, 1);
    batches.add(0, 0.99, 2, 2, 1);
    batches.add(1, 0.5, 3, 3, 1);
    batches.add(1, 0.01, 4, 4, 1);

    const groups: [number, number, number][] = [];
    batches.forEach((colour, alpha, xyr) => groups.push([colour, alpha, xyr.length / 3]));
    expect(groups).toEqual([
      [0, 1, 2],
      [1, 10 / ALPHA_STEPS, 1],
    ]);
  });

  it("starts each frame empty", () => {
    const batches = new DotBatches();
    batches.reset(1);
    batches.add(0, 1, 1, 1, 1);
    batches.reset(1);
    let drawn = 0;
    batches.forEach(() => drawn++);
    expect(drawn).toBe(0);
  });
});
