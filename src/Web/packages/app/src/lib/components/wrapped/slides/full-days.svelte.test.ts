import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import {
  WrappedSlideKind,
  WrappedUnit,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { registry, type BuildContext } from "../engine/dot-field.svelte.js";
import type { SlideEntry } from "../engine/story.js";
import { noteOf } from "../share/share-card.js";
import { PAYLOADS } from "./slide-payloads.fixtures.js";
import SlideOnScreen from "./SlideOnScreen.test.svelte";

const slide = {
  kind: WrappedSlideKind.FullDays,
  seconds: 9,
  ...PAYLOADS[WrappedSlideKind.FullDays],
} as WrappedSlide;

const story: WrappedStory = {
  year: 2026,
  unit: WrappedUnit.Mgdl,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: Array.from({ length: 365 }, (_, day) => ({
    day,
    date: new Date(Date.UTC(2026, 0, 1 + day)).toISOString().slice(0, 10),
    tirPercent: 50 + (day % 50),
    full: day % 40 === 0,
    coverage: 1,
  })),
  dots: Array.from({ length: 1460 }, (_, i) => ({
    day: Math.floor(i / 4),
    minute: (i % 4) * 360 + 90,
    mgdl: 100,
  })),
  slides: [slide],
};

const entry: SlideEntry<WrappedSlide> = { type: "slide", chapter: "Moments", seconds: 9, slide };

describe("the full days slide", () => {
  it("describes the chart to a screen reader only, and leaves it out of the share card", async () => {
    const { container } = await render(SlideOnScreen, { entry, story });
    const description = page.getByText("Each column is one day of your year");
    await expect.element(description).toBeInTheDocument();
    expect(description.element().closest("[aria-hidden]")).toBeNull();

    const { width, height } = description.element().getBoundingClientRect();
    expect(width * height).toBeLessThanOrEqual(1);
    const body = container.querySelector(".slide-body")!;
    const inFlow = [...body.children].filter((el) => getComputedStyle(el).position !== "absolute");
    expect(inFlow.at(-1)).toBe(container.querySelector(".calendar"));
    expect(noteOf(entry)).toBeNull();
  });

  it("sends the dots back to the sky when the skyline takes over", async () => {
    await render(SlideOnScreen, { entry, story });
    const ctx: BuildContext = {
      w: 300,
      h: 300,
      dots: [0, 1, 2].map((day) => ({ day, minute: 600, mgdl: 100 })),
      days: 365,
      range: { low: 70, high: 180 },
      skyAt: () => ({ x: 0, y: 0 }),
    };
    const sent = () => registry.for(entry)?.build(ctx);
    expect(sent()?.some((target) => target !== null)).toBe(true);

    await expect.poll(sent, { timeout: 5000 }).toEqual([null, null, null]);
  });
});
