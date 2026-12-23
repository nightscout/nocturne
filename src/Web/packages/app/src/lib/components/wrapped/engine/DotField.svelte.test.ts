import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import DotField from "./DotField.svelte";
import { Registry, plot, registry as shared, type Build } from "./dot-field.svelte.js";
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
  document.body.replaceChildren();
});

async function field(registry: Registry, slide: object) {
  return render(DotField, { slide, dots, days: 2, rangeLowMgdl: 70, rangeHighMgdl: 180, registry });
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
