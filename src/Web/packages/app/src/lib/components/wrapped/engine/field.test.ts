import { describe, expect, it } from "vitest";
import {
  FADE_MS,
  FLIGHT_MS,
  JITTER_MS,
  STAGGER_MS,
  bezier,
  ease,
  flightDelay,
  flightProgress,
  latestFor,
  makeStars,
  mixRgb,
  planFlight,
  stateAt,
  type DotState,
  type Flight,
} from "./field.js";
import { Registry, plot, type Build } from "./dot-field.svelte.js";

const from: DotState = { x: 0, y: 0, r: 1, c: [0, 0, 0], a: 0.2 };
const to: DotState = { x: 100, y: 200, r: 3, c: [200, 100, 50], a: 1 };

function flight(delay = 0): Flight {
  return { from, to, cx: 50, cy: 100, delay, sky: false };
}

describe("flight timing", () => {
  it("staggers set-off by each target's order, plus the dot's own jitter", () => {
    expect(flightDelay(0, 0, "fly")).toBe(0);
    expect(flightDelay(1, 0, "fly")).toBe(STAGGER_MS);
    expect(flightDelay(0.5, 1, "fly")).toBe(STAGGER_MS / 2 + JITTER_MS);
  });

  it("orders a target with no order by the dot's jitter", () => {
    expect(flightDelay(undefined, 0.25, "fly")).toBe(0.25 * STAGGER_MS + 0.25 * JITTER_MS);
  });

  it("starts every dot at once when it fades", () => {
    expect(flightDelay(1, 1, "fade")).toBe(0);
  });

  it("waits out the delay, then runs for the flight's length", () => {
    const f = flight(300);
    expect(flightProgress(f, 0, "fly")).toBe(0);
    expect(flightProgress(f, 300, "fly")).toBe(0);
    expect(flightProgress(f, 300 + FLIGHT_MS / 2, "fly")).toBeCloseTo(0.5);
    expect(flightProgress(f, 300 + FLIGHT_MS * 2, "fly")).toBe(1);
  });

  it("eases in and out, symmetric about the middle", () => {
    expect(ease(0)).toBe(0);
    expect(ease(1)).toBe(1);
    expect(ease(0.5)).toBeCloseTo(0.5);
    expect(ease(0.25) + ease(0.75)).toBeCloseTo(1);
  });
});

describe("a flying dot", () => {
  it("leaves from where it was and lands on its target", () => {
    expect(stateAt(flight(), 0, "fly")).toEqual(from);
    expect(stateAt(flight(), FLIGHT_MS, "fly")).toEqual(to);
  });

  it("bows through its control point on the way", () => {
    const mid = stateAt(flight(), FLIGHT_MS / 2, "fly");
    expect(mid.x).toBeCloseTo(bezier(0, 50, 100, 0.5));
    expect(mid.y).toBeCloseTo(bezier(0, 100, 200, 0.5));
  });

  it("takes on its new colour, size and opacity as it flies", () => {
    const mid = stateAt(flight(), FLIGHT_MS / 2, "fly");
    expect(mid.c[0]).toBeCloseTo(100);
    expect(mid.c[1]).toBeCloseTo(50);
    expect(mid.c[2]).toBeCloseTo(25);
    expect(mid.r).toBeCloseTo(2);
    expect(mid.a).toBeCloseTo(0.6);
  });

  it("bows further on a long flight than a short one, and not at all on the spot", () => {
    const star = makeStars(1, 7)[0]!;
    const viewport = { w: 400, h: 800 };
    const still = planFlight(from, { ...from }, star, viewport, 0, false, "fly");
    expect(still.cx).toBe(0);
    expect(still.cy).toBe(0);
    const near = planFlight(from, { ...to, x: 30, y: 0 }, star, viewport, 0, false, "fly");
    const far = planFlight(from, { ...to, x: 600, y: 0 }, star, viewport, 0, false, "fly");
    expect(Math.abs(far.cy - 0)).toBeGreaterThan(Math.abs(near.cy - 0));
  });
});

describe("a fading dot (reduced motion)", () => {
  it("dims where it was, then comes up where it goes, never between", () => {
    const f = flight();
    const early = stateAt(f, FADE_MS * 0.25, "fade");
    expect(early.x).toBe(from.x);
    expect(early.a).toBeCloseTo(from.a * 0.5);

    const late = stateAt(f, FADE_MS * 0.75, "fade");
    expect(late.x).toBe(to.x);
    expect(late.c).toEqual(to.c);
    expect(late.a).toBeCloseTo(to.a * 0.5);

    expect(stateAt(f, FADE_MS, "fade")).toEqual(to);
  });
});

describe("colour interpolation", () => {
  it("mixes each channel linearly", () => {
    expect(mixRgb([0, 0, 0], [255, 255, 255], 0)).toEqual([0, 0, 0]);
    expect(mixRgb([0, 0, 0], [255, 255, 255], 1)).toEqual([255, 255, 255]);
    expect(mixRgb([10, 20, 30], [30, 60, 90], 0.5)).toEqual([20, 40, 60]);
  });
});

describe("stars", () => {
  it("places the same sky for the same seed, in the upper two thirds", () => {
    const a = makeStars(50, 2026);
    expect(makeStars(50, 2026)).toEqual(a);
    expect(a.every((s) => s.v >= 0 && s.v <= 0.66 && s.u >= 0 && s.u < 1)).toBe(true);
  });
});

describe("the registry", () => {
  const nowhere: Build = () => [];
  const el = {} as HTMLElement;

  it("picks the newest registration made for a slide", () => {
    const a = {};
    const b = {};
    const regs = [
      { slide: a, n: 1 },
      { slide: b, n: 2 },
      { slide: a, n: 3 },
    ];
    expect(latestFor(regs, a)?.n).toBe(3);
    expect(latestFor(regs, b)?.n).toBe(2);
    expect(latestFor(regs, {})).toBeUndefined();
  });

  it("keeps a slide's newest formation while the one it replaces is still leaving", () => {
    const registry = new Registry();
    const slide = {};
    const first = plot(el, { slide, build: nowhere }, registry);
    const second: Build = () => [null];
    plot(el, { slide, build: second }, registry);
    first.destroy();

    expect(registry.for(slide)?.build).toBe(second);
  });

  it("follows an update in place and forgets a destroyed registration", () => {
    const registry = new Registry();
    const slide = {};
    const action = plot(el, { slide, build: nowhere }, registry);
    const next: Build = () => [null];
    action.update({ slide, build: next });
    expect(registry.for(slide)?.build).toBe(next);
    expect(registry.regs).toHaveLength(1);

    action.destroy();
    expect(registry.for(slide)).toBeUndefined();
  });
});
