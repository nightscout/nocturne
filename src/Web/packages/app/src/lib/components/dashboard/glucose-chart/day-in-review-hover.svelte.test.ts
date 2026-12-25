import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const served = vi.hoisted(() => ({ data: null as unknown }));
vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: vi.fn(() => remoteQuery(() => served.data)),
}));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));

import { transformChartData } from "@nocturne/charts/core";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import Harness from "./DayInReviewHarness.test.svelte";

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
const from = new Date(2026, 5, 10).getTime();
const to = from + 24 * HOUR;
const minutes = (step: number, offset = 0) =>
  Array.from({ length: (24 * 60) / step }, (_, i) => from + (i * step + offset) * MINUTE);

/** A day whose readings stop for the hours from 8 to 16, with insulin and basal rows all through it. */
function day() {
  return transformChartData({
    maxBasalRate: 2,
    maxIob: 3,
    minIob: 0,
    maxCob: 40,
    glucoseData: minutes(5, 2)
      .filter((time) => time < from + 8 * HOUR || time > from + 16 * HOUR)
      .map((time, i, times) => ({
        time,
        sgv: 137,
        startsRun: i > 0 && time - times[i - 1] > 15 * MINUTE,
      })),
    iobSeries: minutes(5).map((timestamp) => ({ timestamp, value: 1.5 })),
    cobSeries: minutes(5).map((timestamp) => ({ timestamp, value: 20 })),
    basalSeries: minutes(5).map((timestamp) => ({ timestamp, rate: 0.8, scheduledRate: 0.8 })),
  });
}

/** Hovers over the basal track, near the top of the plot, at a fraction of its width. */
async function hoverBasal(fraction: number) {
  const plot = page.getByTestId("glucose-plot");
  await vi.waitFor(() => expect(plot.element().querySelector("svg path")).not.toBeNull());
  const box = plot.element().getBoundingClientRect();
  return vi.waitFor(async () => {
    await userEvent.hover(plot, { position: { x: box.width * fraction, y: 24 } });
    const tooltip = document.querySelector<HTMLElement>(".lc-tooltip-root");
    expect(tooltip).not.toBeNull();
    return { tooltip: tooltip!, plot: plot.element() };
  }, 5000);
}

describe("the hover on Day in review", () => {
  beforeEach(() => {
    glucoseUnits.current = "mg/dl";
    served.data = day();
  });

  it.each([0.2, 0.213, 0.226, 0.239, 0.252, 0.8])(
    "over the basal track shows the reading there, and its point on the line, at %s of the width",
    async (fraction) => {
      await render(Harness, { dateRange: { from: new Date(from), to: new Date(to) } });
      const { tooltip, plot } = await hoverBasal(fraction);

      await expect.poll(() => tooltip.textContent).toContain("137 mg/dL");
      expect(tooltip.textContent).not.toContain("NaN");
      expect(tooltip.textContent).toContain("Basal");
      const heights = [...plot.querySelectorAll<SVGCircleElement>(".lc-highlight-point")].map(
        (point) => Number(point.getAttribute("cy"))
      );
      expect(heights.length).toBeGreaterThan(0);
      expect(heights.every(Number.isFinite)).toBe(true);
    }
  );

  it("shows the insulin there and no glucose where the sensor gave no reading", async () => {
    await render(Harness, { dateRange: { from: new Date(from), to: new Date(to) } });
    const { tooltip } = await hoverBasal(0.5);

    expect(tooltip.textContent).toContain("IOB");
    expect(tooltip.textContent).toContain("Basal");
    expect(tooltip.textContent).not.toContain("Glucose");
    expect(tooltip.textContent).not.toContain("NaN");
  });
});
