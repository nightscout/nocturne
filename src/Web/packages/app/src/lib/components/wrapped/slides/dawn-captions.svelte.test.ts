import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { expect, it } from "vitest";
import { WrappedSlideKind, WrappedUnit, type WrappedSlide } from "@nocturne/api-client";
import { noteOf } from "../share/share-card.js";
import type { SlideEntry } from "../engine/story.js";
import SlideOnScreen from "./SlideOnScreen.test.svelte";

it("tells what a dot of the lows is to a screen reader only", async () => {
  const slide = {
    kind: WrappedSlideKind.ComingBack,
    seconds: 7,
    comingBack: { lows: 120, medianMinutes: 18, recoveries: [12, 18] },
  } as WrappedSlide;
  const entry: SlideEntry<WrappedSlide> = { type: "slide", chapter: "Back", seconds: 7, slide };
  await render(SlideOnScreen, {
    entry,
    story: { year: 2026, unit: WrappedUnit.Mgdl, days: [], dots: [], slides: [slide] },
  });

  const told = page.getByText("Each dot is one low, placed by the minutes it took.");
  await expect.element(told).toBeInTheDocument();
  const { width, height } = told.element().getBoundingClientRect();
  expect(width * height).toBeLessThanOrEqual(1);
  expect(told.element().closest("[aria-hidden]")).toBeNull();
  expect(noteOf(entry) ?? "").not.toContain("dot");
});
