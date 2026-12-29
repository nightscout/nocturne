import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { expect, it } from "vitest";
import {
  WrappedGrowthFigure,
  WrappedSlideKind,
  WrappedUnit,
  type WrappedSlide,
} from "@nocturne/api-client";
import { noteOf } from "../share/share-card.js";
import type { SlideEntry } from "../engine/story.js";
import SlideOnScreen from "./SlideOnScreen.test.svelte";

const K = WrappedSlideKind;
const F = WrappedGrowthFigure;

it.each([
  [
    K.Growth,
    { growth: { figure: F.TimeInRange, from: 58, to: 70 } },
    "Each dot is 1% of your time.",
  ],
  [K.Growth, { growth: { figure: F.Gmi, from: 7.4, to: 6.8 } }, "Each dot is 0.1%."],
  [K.Growth, { growth: { figure: F.Cv, from: 38, to: 33 } }, "Each dot is 1%."],
  [
    K.ComingBack,
    { comingBack: { lows: 120, medianMinutes: 18, recoveries: [12, 18] } },
    "Each dot is one low, placed by the minutes it took.",
  ],
])("%s tells what a dot is to a screen reader only: %#", async (kind, payload, words) => {
  const slide = { kind, seconds: 7, ...payload } as WrappedSlide;
  const entry: SlideEntry<WrappedSlide> = { type: "slide", chapter: "Growth", seconds: 7, slide };
  await render(SlideOnScreen, {
    entry,
    story: { year: 2026, unit: WrappedUnit.Mgdl, days: [], dots: [], slides: [slide] },
  });

  const told = page.getByText(words, { exact: true });
  await expect.element(told).toBeInTheDocument();
  const { width, height } = told.element().getBoundingClientRect();
  expect(width * height).toBeLessThanOrEqual(1);
  expect(told.element().closest("[aria-hidden]")).toBeNull();
  expect(noteOf(entry) ?? "").not.toContain("dot");
});
