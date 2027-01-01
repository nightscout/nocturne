import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/chart-data.remote.js", async () => {
  const { emptyChartDataQuery } = await import("#lib/test-stubs/empty-chart-data.js");
  return { getChartData: vi.fn(() => emptyChartDataQuery()) };
});
vi.mock("#lib/api/entries.remote.js", () => ({ getEntryById: vi.fn(), getEntries: vi.fn() }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));

import { createLegendState, GlucoseChart } from "@nocturne/charts";
import { transformChartData } from "@nocturne/charts/core";
import { hoverUntil } from "#lib/test-stubs/hover-until.js";
import { chartShowUnsmoothed } from "#lib/stores/appearance-store.svelte.js";
import { glucoseChartLabels } from "./chart-labels.svelte";
import Harness from "./DeferredPlotHarness.test.svelte";

const MINUTE = 60_000;
const start = Date.UTC(2026, 9, 29, 6);
const at = (minutes: number) => new Date(start + minutes * MINUTE);

interface Reading {
  time: number;
  sgv: number;
  startsRun?: boolean;
  unsmoothedBehindMgdl?: number;
}

/** Thirteen readings in an hour, with a gap before the eighth; the sensor read 30 more each time. */
const smoothed: Reading[] = Array.from({ length: 13 }, (_, i) => ({
  time: at(i * 5).getTime(),
  sgv: 120,
  startsRun: i === 7,
  unsmoothedBehindMgdl: 150,
}));
const plain = smoothed.map(({ unsmoothedBehindMgdl: _, ...reading }) => reading);

const ring = () =>
  page
    .getByTestId("glucose-plot")
    .element()
    .querySelector<SVGPathElement>("[data-testid=unsmoothed-points]");
const radius = () => Number(/a([\d.]+),/.exec(ring()?.getAttribute("d") ?? "")?.[1]);
/** The left and the middle of each ring. */
const points = () =>
  [...(ring()?.getAttribute("d") ?? "").matchAll(/M([-\d.]+),([-\d.]+)/g)].map(([, x, y]) => ({
    x: Number(x),
    y: Number(y),
  }));
const entry = () => page.getByRole("button", { name: "Unsmoothed", exact: true });

async function chart(
  glucoseData: Reading[],
  {
    brushDomain = null,
    variant = "default",
  }: { brushDomain?: [Date, Date] | null; variant?: "default" | "nightscout" } = {}
) {
  const legend = createLegendState();
  await render(GlucoseChart, {
    data: transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData,
    }),
    xDomain: { from: at(0), to: at(60) },
    legend,
    brushDomain,
    variant,
    glucoseUnits: "mg/dl",
    labels: glucoseChartLabels(),
    format: { locale: "en-US", hour12: true },
    heightClass: "h-[400px] w-[600px]",
    padding: { left: 0, right: 0, top: 8, bottom: 30 },
  });
  await vi.waitFor(() =>
    expect(
      page.getByTestId("glucose-plot").element().querySelector("circle, path.stroke-2")
    ).not.toBeNull()
  );
  return legend;
}

const lines = () =>
  [...page.getByTestId("glucose-plot").element().querySelectorAll("path.stroke-2")].map((path) =>
    path.getAttribute("d")
  );

afterEach(() => {
  chartShowUnsmoothed.current = true;
});

describe("the unsmoothed values on the chart", () => {
  it("are one hollow point for each reading, above the line and behind it", async () => {
    await chart(smoothed);

    await expect.poll(() => points().length).toBe(smoothed.length);
    const shown = page.getByTestId("glucose-plot").element().querySelector("circle")!;
    expect(points()[0].y).toBeLessThan(Number(shown.getAttribute("cy")));
    const drawn = ring()!;
    expect(getComputedStyle(drawn).fill).toBe("none");
    expect(getComputedStyle(drawn).stroke).not.toBe("none");
    const line = page.getByTestId("glucose-plot").element().querySelector("path.stroke-2")!;
    expect(drawn.compareDocumentPosition(line) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it.each([
    ["whole", null, 13],
    // The seven readings in the window, and two more on each side.
    ["zoomed across the gap", [at(20), at(50)], 11],
  ] as const)("are joined by no line, %s", async (_, zoom, count) => {
    const brushDomain: [Date, Date] | null = zoom ? [zoom[0], zoom[1]] : null;
    const legend = await chart(smoothed, { brushDomain });
    await expect.poll(() => points().length).toBe(count);
    expect(ring()!.getAttribute("d")).toMatch(
      /^(M[-\d.]+,[-\d.]+(a[-\d.]+,[-\d.]+ 0 1,0 [-\d.]+,0){2})+$/
    );
    await expect.poll(() => lines().length).toBeGreaterThan(0);
    const withPoints = lines();

    legend.toggle("unsmoothed");

    await expect.poll(() => points().length).toBe(0);
    expect(lines()).toEqual(withPoints);
  });

  it.each([
    ["as large as they are for a few readings", 13, 2.4],
    ["smaller for more readings", 500, 1.8],
    ["no smaller than can be seen for the most", 1441, 0.9],
  ])("are %s", async (_, count, expected) => {
    await chart(
      Array.from({ length: count }, (_, i) => ({
        time: start + (i * 60 * MINUTE) / (count - 1),
        sgv: 120,
        unsmoothedBehindMgdl: 150,
      }))
    );

    await expect.poll(radius).toBeCloseTo(expected);
    expect(points()).toHaveLength(count);
  });

  it("are drawn in the Nightscout theme's chart too", async () => {
    await chart(smoothed, { variant: "nightscout" });

    await expect.poll(() => points().length).toBe(smoothed.length);
  });

  it("leave no trace for readings with one value", async () => {
    await chart(plain);

    await expect.element(page.getByRole("button", { name: "IOB", exact: true })).toBeVisible();
    expect(points()).toHaveLength(0);
    await expect.element(entry()).not.toBeInTheDocument();
  });

  it("have a legend entry only while one is in view", async () => {
    const early = smoothed.map((reading, i) => (i < 3 ? reading : plain[i]));
    await chart(early, { brushDomain: [at(30), at(60)] });

    await expect.element(page.getByRole("button", { name: "IOB", exact: true })).toBeVisible();
    await expect.element(entry()).not.toBeInTheDocument();
  });

  it("are in the tooltip beside the shown value, until the legend hides them", async () => {
    const legend = await chart(smoothed);
    const plot = page.getByTestId("glucose-plot");
    const box = plot.element().getBoundingClientRect();
    const tooltip = (text: RegExp) =>
      hoverUntil(plot, { x: box.width / 2, y: box.height / 2 }, () => {
        const shown = document.querySelector<HTMLElement>(".lc-tooltip-root");
        expect(shown?.textContent).toMatch(text);
        return shown!;
      });

    expect((await tooltip(/Glucose\s*120 mg\/dL/)).textContent).toMatch(/Unsmoothed\s*150 mg\/dL/);

    legend.toggle("unsmoothed");
    await expect
      .poll(() => document.querySelector(".lc-tooltip-root")?.textContent ?? "")
      .not.toContain("Unsmoothed");
  });
});

describe("the legend entry and the setting", () => {
  const card = () =>
    render(Harness, {
      props: {
        initiallyDeferred: false,
        glucoseData: [10, 5].map((minutes) => ({
          time: Date.now() - minutes * MINUTE,
          sgv: 110,
          unsmoothedBehindMgdl: 130,
        })),
        onready: () => {},
      },
    });

  it("are one: the entry changes the setting, and the setting the chart", async () => {
    const view = await card();
    await expect.poll(() => points().length).toBe(2);

    await entry().click();
    await expect.poll(() => points().length).toBe(0);
    expect(chartShowUnsmoothed.current).toBe(false);
    await expect.element(entry()).toBeVisible();

    chartShowUnsmoothed.current = true;
    await expect.poll(() => points().length).toBe(2);

    await entry().click();
    await view.unmount();
    await card();
    await expect.element(entry()).toBeVisible();
    expect(points()).toHaveLength(0);
  });
});
