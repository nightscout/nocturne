import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it } from "vitest";
import {
  WrappedArchetype,
  WrappedSlideKind,
  WrappedUnit,
  type WrappedStory,
} from "@nocturne/api-client";
import { lowestContrast, wordsOn } from "#lib/test-utils/painted-contrast.js";
import PublicStory from "./PublicStory.svelte";

const story: WrappedStory = {
  year: 2026,
  unit: WrappedUnit.Mgdl,
  hour12: true,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: [{ day: 0, date: "2026-01-01", tirPercent: 50, full: true, coverage: 1 }],
  dots: [],
  slides: [
    {
      kind: WrappedSlideKind.Coda,
      chapter: "Coda",
      seconds: 60,
      coda: {
        archetype: WrappedArchetype.WeekendRider,
        readings: 98_765,
        tirPercent: 78,
        headlines: [],
      },
    },
  ] as WrappedStory["slides"],
};

const slideNow = () => document.querySelector("[data-story-slide]")!;

describe.each([
  [1280, 800],
  [390, 844],
  [360, 640],
  [667, 375],
  [568, 320],
  [1920, 1080],
])("the last pages on a %i by %i screen", (width, height) => {
  beforeEach(async () => {
    await page.viewport(width, height);
    const still = document.createElement("style");
    still.dataset.still = "";
    still.textContent = "* { animation: none !important; transition: none !important }";
    document.head.append(still);
    return () => still.remove();
  });

  it("keep every word at WCAG AA against the sunrise", async () => {
    await render(PublicStory, {
      story,
      referralLink: "https://example.com/",
      title: "Shared year in review",
    });
    await expect.element(page.getByText("You are")).toBeVisible();
    await expect.poll(() => document.querySelector(".horizon.shown")).not.toBeNull();
    const low: Record<string, number> = {};
    const measure = async () => {
      for (const [text, ratio] of Object.entries(await lowestContrast(wordsOn(slideNow()))))
        if (ratio < 4.5) low[text] = ratio;
    };
    await measure();

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByRole("link", { name: "Get Nocturne" })).toBeVisible();
    await expect.poll(() => document.querySelectorAll("[data-story-slide]")).toHaveLength(1);
    await measure();

    expect(low).toEqual({});
  });

  it("draw the button's words with no shadow", async () => {
    await render(PublicStory, { story, referralLink: "https://example.com/", title: "Shared" });
    await userEvent.keyboard("{ArrowRight}");
    const link = page.getByRole("link", { name: "Get Nocturne" });
    await expect.element(link).toBeVisible();
    expect(getComputedStyle(link.element()).textShadow).toBe("none");
  });
});
