import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { makeVariedProfile } from "./people-fixtures.js";
import ReviewProfile from "./ReviewProfile.svelte";

const thresholds = { veryLow: 54, low: 70, high: 180, veryHigh: 250, sufficientWear: 70 };

function flat(value: number): number[] {
  return Array.from({ length: 24 }, () => value);
}

function zones(): string[] {
  return [...document.querySelectorAll("[data-zone]")].map(
    (zone) => zone.getAttribute("data-zone") ?? ""
  );
}

function classes(zone: string): string[] {
  return [...document.querySelectorAll(`[data-zone="${zone}"] path`)].map(
    (path) => path.getAttribute("class") ?? ""
  );
}

beforeEach(async () => {
  await page.viewport(420, 320);
  glucoseUnits.current = "mg/dl";
});

afterEach(() => {
  glucoseUnits.current = "mg/dl";
  document.documentElement.classList.remove("dark");
  document.documentElement.style.colorScheme = "";
  document.body.classList.remove("bg-background");
});

describe("the compact glucose by hour", () => {
  it("draws each band and the median once in each glucose range, in that range's colour", async () => {
    await render(ReviewProfile, {
      profile: makeVariedProfile(),
      thresholds,
      limited: false,
      class: "h-8 w-40",
    });

    const chart = page.getByTestId("review-profile");
    await expect.element(chart).toBeVisible();
    expect(chart.element().getAttribute("data-size")).toBe("compact");
    await expect.poll(zones).toEqual(["very-low", "low", "in-range", "high", "very-high"]);
    for (const zone of zones()) {
      const [outer, inner, median] = classes(zone);
      expect(outer).toContain(`fill-glucose-${zone}/25`);
      expect(inner).toContain(`fill-glucose-${zone}/55`);
      expect(median).toContain(`stroke-glucose-${zone}`);
    }
    await page.screenshot({ path: "test-results/agp-compact-light.png" });
  });

  it("clips each range to its own height, so no two ranges draw over the same place", async () => {
    await render(ReviewProfile, {
      profile: makeVariedProfile(),
      thresholds,
      limited: false,
      class: "h-8 w-40",
    });
    await expect.element(page.getByTestId("review-profile")).toBeVisible();
    await expect.poll(() => document.querySelectorAll("clipPath path").length).toBe(5);

    // Each clip is a rectangle drawn from its top left corner: "M x,y h width v height ...".
    const clips = [...document.querySelectorAll("clipPath path")].map((path) => {
      const [, top, height] = /^M[^,]+,(\S+) h\S+ v(\S+)/.exec(path.getAttribute("d") ?? "") ?? [];
      return { top: Number(top), bottom: Number(top) + Number(height) };
    });
    for (let i = 1; i < clips.length; i++) {
      expect(clips[i].bottom).toBeCloseTo(clips[i - 1].top, 3);
    }
  });

  it("draws only the ranges the profile reaches", async () => {
    await render(ReviewProfile, {
      profile: { p5: flat(90), p25: flat(100), p50: flat(120), p75: flat(140), p95: flat(170) },
      thresholds,
      limited: false,
      class: "h-8 w-40",
    });

    await expect.element(page.getByTestId("review-profile")).toBeVisible();
    await expect.poll(zones).toEqual(["in-range"]);
  });

  it("draws the profile with no range colour when the review states no edges", async () => {
    await render(ReviewProfile, {
      profile: makeVariedProfile(),
      thresholds: {},
      limited: false,
      class: "h-8 w-40",
    });

    await expect.element(page.getByTestId("review-profile")).toBeVisible();
    await expect.poll(zones).toEqual(["unknown"]);
    expect(classes("unknown")[2]).toContain("stroke-foreground");
  });

  it("has no axis, no value and no percentile name, and marks each low hour", async () => {
    await render(ReviewProfile, {
      profile: makeVariedProfile(),
      thresholds,
      limited: false,
      class: "h-8 w-40",
    });

    const chart = page.getByTestId("review-profile");
    await expect.element(chart).toBeVisible();
    await expect.poll(() => chart.element().querySelectorAll("circle").length).toBe(6);
    expect(chart.element().querySelectorAll("text")).toHaveLength(0);
    expect(chart.element().getAttribute("aria-label")).toMatch(
      /^Glucose by hour\. Lowest median at .+\. Highest 95th percentile at .+\.$/
    );
  });

  it("draws nothing for a profile with no hour", async () => {
    await render(ReviewProfile, {
      profile: { p5: [], p25: [], p50: [], p75: [], p95: [] },
      thresholds,
      limited: false,
    });

    expect(page.getByTestId("review-profile").elements()).toHaveLength(0);
  });
});

describe("the full glucose by hour", () => {
  async function renderFull(limited = false) {
    return render(ReviewProfile, {
      profile: makeVariedProfile(),
      thresholds,
      limited,
      size: "full",
      class: "h-44 w-[352px]",
    });
  }

  function texts(testId: string): (string | undefined)[] {
    return page
      .getByTestId(testId)
      .elements()
      .map((element) => element.textContent?.trim());
  }

  it("states the target range, each percentile and the hours of the day", async () => {
    await renderFull();

    const chart = page.getByTestId("profile-chart");
    await expect.element(chart).toBeVisible();
    await expect.poll(zones).toEqual(["very-low", "low", "in-range", "high", "very-high"]);
    expect(texts("review-profile-edge")).toEqual(["70", "180"]);
    expect(texts("review-profile-percentile")).toEqual(["95%", "75%", "50%", "25%", "5%"]);
    const text = chart.element().textContent ?? "";
    expect(text).toContain("100");
    expect(text).toContain("200");
    await page.screenshot({ path: "test-results/agp-full-light.png" });
  });

  it("keeps the percentile names apart where the bands end close together", async () => {
    await render(ReviewProfile, {
      profile: { p5: flat(118), p25: flat(119), p50: flat(120), p75: flat(121), p95: flat(122) },
      thresholds,
      limited: false,
      size: "full",
      class: "h-44 w-[352px]",
    });

    await expect.element(page.getByTestId("profile-chart")).toBeVisible();
    await expect
      .poll(() => page.getByTestId("review-profile-percentile").elements().length)
      .toBe(5);
    const tops = page
      .getByTestId("review-profile-percentile")
      .elements()
      .map((name) => name.getBoundingClientRect().top);
    for (let i = 1; i < tops.length; i++) {
      expect(tops[i] - tops[i - 1]).toBeGreaterThanOrEqual(10);
    }
  });

  it("states its figures in mmol/L for a viewer who reads mmol/L", async () => {
    glucoseUnits.current = "mmol";
    await renderFull();

    await expect.element(page.getByTestId("profile-chart")).toBeVisible();
    await expect.poll(() => texts("review-profile-edge")).toEqual(["3.9", "10.0"]);
    expect(page.getByTestId("profile-chart").element().textContent).toContain("5.0");
    await page.screenshot({ path: "test-results/agp-full-mmol-light.png" });
  });

  it("states the figures of the hour under the pointer", async () => {
    await renderFull();
    const chart = page.getByTestId("profile-chart");
    await expect.element(chart).toBeVisible();

    await userEvent.hover(chart, { position: { x: 176, y: 80 } });

    await expect.element(page.getByText(/mg\/dL/)).toBeVisible();
  });

  it("states the figure the API gave under the pointer, not the one held at the edge of the span", async () => {
    await render(ReviewProfile, {
      profile: { p5: flat(30), p25: flat(100), p50: flat(120), p75: flat(140), p95: flat(170) },
      thresholds,
      limited: false,
      size: "full",
      class: "h-44 w-[352px]",
    });
    const chart = page.getByTestId("profile-chart");
    await expect.element(chart).toBeVisible();

    await userEvent.hover(chart, { position: { x: 176, y: 80 } });

    await expect.element(page.getByText(/mg\/dL/)).toBeVisible();
    await expect.element(page.getByText("30", { exact: true })).toBeVisible();
  });

  it("hatches the plot and says so when the sensor was worn too little", async () => {
    await renderFull(true);

    const chart = page.getByTestId("profile-chart");
    await expect.element(chart).toBeVisible();
    expect(chart.element().hasAttribute("data-limited")).toBe(true);
    expect(chart.element().getAttribute("aria-label")).toMatch(/Limited data\.$/);
    await page.screenshot({ path: "test-results/agp-full-limited-light.png" });
  });

  it("draws in the dark scheme", async () => {
    document.documentElement.classList.add("dark");
    document.documentElement.style.colorScheme = "dark";
    document.body.classList.add("bg-background");
    await renderFull();

    await expect.element(page.getByTestId("profile-chart")).toBeVisible();
    await expect.poll(zones).toHaveLength(5);
    await page.screenshot({ path: "test-results/agp-full-dark.png" });
  });
});
