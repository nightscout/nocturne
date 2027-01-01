import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, it, expect, vi } from "vitest";
import type { ChartThresholdsDto } from "@nocturne/api-client";
import { FALLBACK_GLUCOSE_THRESHOLDS, GLUCOSE_NEUTRAL_COLOR } from "@nocturne/charts/core";
import Harness from "./GlucoseSparklineHarness.test.svelte";

const realtime = vi.hoisted(() => ({
  chartThresholds: null as ChartThresholdsDto | null,
}));

vi.mock("#lib/stores/realtime-store.svelte.js", async () => {
  const { resolveChartThresholds } = await import("@nocturne/charts/core");
  return {
    tenantChartThresholds: () => ({
      get current() {
        return resolveChartThresholds(realtime.chartThresholds);
      },
    }),
  };
});

/** What the server sends for a tenant with no profile. */
const NO_CUTS_SERVED = { veryLow: 0, low: 0, high: 0, veryHigh: 0 };

const neutralTrace = (container: HTMLElement) =>
  container.querySelector(`path[stroke="${GLUCOSE_NEUTRAL_COLOR}"]`);

const dayStartMills = Date.UTC(2026, 9, 6);
const entries = [90, 140, 200].map((mgdl, i) => ({
  mills: dayStartMills + i * 3_600_000,
  mgdl,
}));

async function veryLowBoundaryOffset(
  thresholds?: ChartThresholdsDto,
  ceiling?: number | null
): Promise<number> {
  const { container } = await render(Harness, { entries, thresholds, ceiling });
  await expect.poll(() => container.querySelectorAll("linearGradient").length).toBeGreaterThan(0);
  const stops = container.querySelector("linearGradient")!.querySelectorAll("stop");
  const veryLowStop = [...stops].find(
    (s) => s.getAttribute("stop-color") === "var(--glucose-very-low)"
  );
  return Number.parseFloat(veryLowStop?.getAttribute("offset") ?? "NaN");
}

const boundaryOffset = (veryLow: number, ceiling: number) => 1 - veryLow / ceiling;

const HIGHEST = 200;
const fallbackCeiling = Math.max(FALLBACK_GLUCOSE_THRESHOLDS.veryHigh, HIGHEST) * 1.05;

describe("GlucoseSparkline day domain", () => {
  beforeEach(() => {
    realtime.chartThresholds = NO_CUTS_SERVED;
  });

  const hour = 3_600_000;
  const berlinDays = [
    { name: "25 hour day", start: 1792879200000, end: 1792969200000 },
    { name: "23 hour day", start: 1774738800000, end: 1774821600000 },
  ];

  async function dataLineExtent(
    readings: Array<{ mills: number; mgdl: number }>,
    day: { startMills: number; endMills: number }
  ) {
    const { container } = await render(Harness, {
      entries: readings,
      day,
    });
    await expect.poll(() => container.querySelector("svg path.lc-area-line")).not.toBeNull();
    const box = (container.querySelector("svg path.lc-area-line") as SVGGraphicsElement).getBBox();
    const plotWidth = container.querySelector("svg")!.getBoundingClientRect().width - 2;
    return { left: box.x, right: box.x + box.width, plotWidth };
  }

  for (const { name, start, end } of berlinDays) {
    it(`draws readings at the first and last millisecond of the ${name} edge to edge`, async () => {
      const { left, right, plotWidth } = await dataLineExtent(
        [
          { mills: start, mgdl: 120 },
          { mills: end - 1, mgdl: 140 },
        ],
        { startMills: start, endMills: end }
      );

      expect(left).toBeCloseTo(0, 0);
      expect(right).toBeCloseTo(plotWidth, 0);
    });

    it(`places a reading two hours before the end of the ${name} by the day's real length`, async () => {
      const { right, plotWidth } = await dataLineExtent(
        [
          { mills: start, mgdl: 120 },
          { mills: end - 2 * hour, mgdl: 140 },
        ],
        { startMills: start, endMills: end }
      );

      expect(right).toBeCloseTo(plotWidth * (1 - (2 * hour) / (end - start)), 0);
    });
  }
});

describe("GlucoseSparkline while the thresholds are not known", () => {
  beforeEach(() => {
    realtime.chartThresholds = null;
  });

  it("draws the trace in one neutral colour, with no range and no threshold lines", async () => {
    const { container } = await render(Harness, { entries, detailed: true, rangeBand: true });

    await expect.poll(() => neutralTrace(container)).not.toBeNull();
    expect(container.querySelectorAll("linearGradient")).toHaveLength(0);
    expect(container.querySelector('[data-testid="sparkline-range-band"]')).toBeNull();
    expect(container.innerHTML).not.toContain("glucose-");
  });

  it("draws the supplied thresholds all the same", async () => {
    const offset = await veryLowBoundaryOffset({ veryLow: 80, low: 100, high: 160, veryHigh: 300 });

    expect(offset).toBeCloseTo(boundaryOffset(80, 300 * 1.05), 2);
  });
});

describe("GlucoseSparkline thresholds", () => {
  beforeEach(() => {
    realtime.chartThresholds = NO_CUTS_SERVED;
  });

  it("sizes its axis to its own readings above the shared very-high cut", async () => {
    const offset = await veryLowBoundaryOffset();

    expect(offset).toBeCloseTo(
      boundaryOffset(FALLBACK_GLUCOSE_THRESHOLDS.veryLow, fallbackCeiling),
      2
    );
  });

  it("rises above the very-high cut for a reading above it", async () => {
    const { container } = await render(Harness, {
      entries: [...entries, { mills: dayStartMills + 5 * 3_600_000, mgdl: 400 }],
    });
    await expect.poll(() => container.querySelectorAll("linearGradient").length).toBeGreaterThan(0);
    const stops = container.querySelector("linearGradient")!.querySelectorAll("stop");
    const veryLow = [...stops].find(
      (s) => s.getAttribute("stop-color") === "var(--glucose-very-low)"
    );

    expect(Number.parseFloat(veryLow!.getAttribute("offset")!)).toBeCloseTo(
      boundaryOffset(FALLBACK_GLUCOSE_THRESHOLDS.veryLow, 400 * 1.05),
      2
    );
  });

  it("takes a supplied very-high cut as the floor of its axis", async () => {
    const offset = await veryLowBoundaryOffset({
      veryLow: 80,
      low: 100,
      high: 160,
      veryHigh: 300,
    });

    expect(offset).toBeCloseTo(boundaryOffset(80, 300 * 1.05), 2);
  });

  it("draws against a ceiling its parent shares", async () => {
    const tall = await veryLowBoundaryOffset(undefined, 400);
    const short = await veryLowBoundaryOffset(undefined, 300);

    expect(tall).toBeCloseTo(boundaryOffset(FALLBACK_GLUCOSE_THRESHOLDS.veryLow, 400), 2);
    expect(short).toBeLessThan(tall);
  });

  it("draws no curve when its parent shares no ceiling", async () => {
    const { container } = await render(Harness, { entries, ceiling: null });

    await new Promise((resolve) => setTimeout(resolve, 200));
    expect(container.querySelector("path.lc-area-line")).toBeNull();
  });

  it("reads the tenant's cut-points from the realtime store", async () => {
    realtime.chartThresholds = { veryLow: 80, low: 100, high: 160, veryHigh: 220 };

    const offset = await veryLowBoundaryOffset();

    expect(offset).toBeCloseTo(boundaryOffset(80, 220 * 1.05), 2);
  });
});

describe("GlucoseSparkline range band", () => {
  beforeEach(() => {
    realtime.chartThresholds = NO_CUTS_SERVED;
  });

  it("shades the range from the low to the high threshold behind the trace", async () => {
    const { container } = await render(Harness, {
      entries,
      thresholds: {
        veryLow: 54,
        low: 70,
        high: 180,
        veryHigh: 250,
      },
      rangeBand: true,
    });

    await expect
      .poll(() => container.querySelector('[data-testid="sparkline-range-band"]'))
      .not.toBeNull();
    const band = container
      .querySelector('[data-testid="sparkline-range-band"]')!
      .getBoundingClientRect();
    const plot = container.querySelector("svg")!.getBoundingClientRect();
    const plotHeight = plot.height - 2;
    expect(band.top - plot.top - 1).toBeCloseTo(plotHeight * (1 - 180 / fallbackCeiling), 0);
    expect(band.height).toBeCloseTo(plotHeight * ((180 - 70) / fallbackCeiling), 0);
  });

  it("shades nothing unless asked", async () => {
    const { container } = await render(Harness, { entries });

    await expect.poll(() => container.querySelectorAll("linearGradient").length).toBeGreaterThan(0);
    expect(container.querySelector('[data-testid="sparkline-range-band"]')).toBeNull();
  });
});

describe("GlucoseSparkline summary", () => {
  it.each([
    [1, "Glucose trace of 1 reading."],
    [2, "Glucose trace of 2 readings."],
  ])("counts %i readings for a screen reader", async (count, text) => {
    const startMills = Date.UTC(2026, 0, 5);
    await render(Harness, {
      entries: Array.from({ length: count }, (_, i) => ({ mills: startMills + i, mgdl: 120 })),
      day: { startMills, endMills: startMills + 86_400_000 },
    });

    await expect.element(page.getByTestId("chart-summary")).toMatchTextContent(text);
  });
});

describe("GlucoseSparkline with readings missing", () => {
  it("breaks the trace before a reading that starts a run, and draws a lone one as a dot", async () => {
    realtime.chartThresholds = null;
    const at = (hour: number, startsRun = false) => ({
      mills: dayStartMills + hour * 3_600_000,
      mgdl: 120,
      startsRun,
    });
    const { container } = await render(Harness, {
      entries: [at(1), at(2), at(10, true), at(11), at(20, true)],
    });

    await expect.poll(() => neutralTrace(container)?.getAttribute("d")).toMatch(/M.*M/);
    expect(container.querySelectorAll("circle")).toHaveLength(1);
  });
});

describe("GlucoseSparkline threshold lines", () => {
  it("draws the low limit in the low colour, not in the very-low one", async () => {
    realtime.chartThresholds = NO_CUTS_SERVED;
    const { container } = await render(Harness, {
      entries,
      detailed: true,
      thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 },
    });

    await expect
      .poll(() => container.querySelector('[class*="stroke-glucose-low/50"]'))
      .not.toBeNull();
    expect(container.querySelector('[class*="stroke-glucose-very-low"]')).toBeNull();
  });
});
