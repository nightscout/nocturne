import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import DotField from "./DotField.svelte";
import { Registry, plot, registry as shared, type Build } from "./dot-field.svelte.js";
import type { Mouse } from "./push.js";
import PlotOnScreen from "./PlotOnScreen.test.svelte";

const dots = [
  { day: 0, minute: 300, mgdl: 110 },
  { day: 1, minute: 700, mgdl: 160 },
];

function box(): HTMLElement {
  const el = document.createElement("div");
  el.style.cssText = "position:fixed;left:0;top:0;width:200px;height:200px";
  document.body.append(el);
  return el;
}

/** Lets the field's retarget run: a frame, the fonts, then a frame more. */
async function settle() {
  const frame = () => new Promise((done) => requestAnimationFrame(() => done(undefined)));
  await frame();
  await document.fonts.ready;
  await frame();
  await frame();
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  document.body.replaceChildren();
});

async function field(registry: Registry, slide: object, mouse?: () => Mouse | undefined) {
  return render(DotField, {
    slide,
    dots,
    days: 2,
    rangeLowMgdl: 70,
    rangeHighMgdl: 180,
    registry,
    ...(mouse ? { mouse } : {}),
  });
}

describe("DotField", () => {
  it("lets the new slide's flight run on when the slide before it leaves", async () => {
    const registry = new Registry();
    const first = {};
    const second = {};
    const buildFirst = vi.fn<Build>(() => []);
    const buildSecond = vi.fn<Build>(() => []);
    const leaving = plot(box(), { slide: first, build: buildFirst }, registry);
    const view = await field(registry, first);
    await vi.waitFor(() => expect(buildFirst).toHaveBeenCalled());

    plot(box(), { slide: second, build: buildSecond }, registry);
    await view.rerender({ slide: second });
    await vi.waitFor(() => expect(buildSecond).toHaveBeenCalledTimes(1));

    leaving.destroy();
    await settle();
    expect(buildSecond).toHaveBeenCalledTimes(1);
  });

  it("sends the dots off again when the current slide's formation changes", async () => {
    const registry = new Registry();
    const slide = {};
    const before = vi.fn<Build>(() => []);
    const after = vi.fn<Build>(() => []);
    const action = plot(box(), { slide, build: before }, registry);
    await field(registry, slide);
    await vi.waitFor(() => expect(before).toHaveBeenCalledTimes(1));

    action.update({ slide, build: after });
    await vi.waitFor(() => expect(after).toHaveBeenCalledTimes(1));
  });

  it("takes a slide's new formation through the action without looping", async () => {
    const slide = {};
    const before: Build = () => [];
    const after: Build = () => [];
    const view = await render(PlotOnScreen, { slide, build: before });
    expect(shared.for(slide)?.build).toBe(before);

    await view.rerender({ build: after });

    expect(shared.for(slide)?.build).toBe(after);
    expect(shared.regs.filter((r) => r.slide === slide)).toHaveLength(1);
  });

  it("pushes the dots of a chart away from the mouse at full rate, then rests on their places", async () => {
    await document.fonts.ready;
    const frames = new Map<number, FrameRequestCallback>();
    let id = 0;
    vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) => {
      frames.set(++id, callback);
      return id;
    });
    vi.stubGlobal("cancelAnimationFrame", (frame: number) => frames.delete(frame));
    const drawn: { x: number; y: number }[] = [];
    vi.spyOn(CanvasRenderingContext2D.prototype, "arc").mockImplementation((x, y) => {
      drawn.push({ x, y });
    });
    let clock = performance.now();
    /** Runs `count` frames at 60 fps and says how many of them drew. */
    const run = (count: number) => {
      let draws = 0;
      for (let i = 0; i < count; i++) {
        clock += 1000 / 60;
        drawn.length = 0;
        const due = [...frames.values()];
        frames.clear();
        due.forEach((callback) => callback(clock));
        if (drawn.length > 0) {
          draws++;
          last = [...drawn];
        }
      }
      return draws;
    };
    let last: { x: number; y: number }[] = [];
    const nearest = () => Math.min(...last.map((p) => Math.hypot(p.x - 100, p.y - 100)));

    let mouse: Mouse | undefined;
    const registry = new Registry();
    const slide = {};
    const build = vi.fn<Build>(({ dots }) =>
      dots.map(() => ({ x: 100, y: 120, r: 2, c: "white", a: 1 }))
    );
    plot(box(), { slide, build }, registry);
    await field(registry, slide, () => mouse);
    await vi.waitFor(() => {
      run(1);
      expect(build).toHaveBeenCalled();
    });
    clock = Math.max(clock, performance.now());
    run(200);

    // A dot at rest breathes by half a px.
    expect(Math.abs(nearest() - 20)).toBeLessThan(1);
    expect(run(60)).toBeLessThanOrEqual(31);

    mouse = { x: 100, y: 100, pressed: false };
    run(60);
    expect(Math.abs(nearest() - 50)).toBeLessThan(1);
    expect(run(60)).toBe(60);

    mouse = undefined;
    run(200);
    expect(Math.abs(nearest() - 20)).toBeLessThan(1);
    expect(run(60)).toBeLessThanOrEqual(31);
  });

  it("draws over the slides only while the current formation asks to", async () => {
    const registry = new Registry();
    const card = {};
    const plain = {};
    plot(box(), { slide: card, build: () => [], over: true }, registry);
    plot(box(), { slide: plain, build: () => [] }, registry);
    const view = await field(registry, card);
    const canvas = () => document.querySelector("canvas")!;
    await vi.waitFor(() => expect(getComputedStyle(canvas()).zIndex).toBe("3"));

    await view.rerender({ slide: plain });
    await vi.waitFor(() => expect(getComputedStyle(canvas()).zIndex).toBe("1"));
  });
});
