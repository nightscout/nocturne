import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, it, expect, vi } from "vitest";
import AmbulatoryGlucoseProfile from "./AmbulatoryGlucoseProfile.svelte";
import type { AveragedStats } from "#lib/api/index.js";
import type { ChartThresholdsDto } from "@nocturne/api-client";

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

// layerchart's AreaChart throws effect_orphan under vitest-browser-svelte, so the
// stub stands in for it and exposes the props the component derives from thresholds.
vi.mock("layerchart", async (importOriginal) => ({
  ...(await importOriginal<typeof import("layerchart")>()),
  AreaChart: (await import("./AreaChartStub.test.svelte")).default,
}));

function makeStats(hours: number[]): AveragedStats[] {
  return hours.map((hour) => ({
    hour,
    median: 140,
    percentiles: {
      p10: 80,
      p25: 100,
      p75: 180,
      p90: 220,
    },
  }));
}

describe("AmbulatoryGlucoseProfile", () => {
  it("shows empty state when no data provided", async () => {
    render(AmbulatoryGlucoseProfile);

    await expect.element(page.getByText("No pattern data")).toBeVisible();
    await expect
      .element(page.getByText("Need more readings to show your typical day"))
      .toBeVisible();
  });

  it("shows empty state with undefined averagedStats", async () => {
    render(AmbulatoryGlucoseProfile, { averagedStats: undefined });

    await expect.element(page.getByText("No pattern data")).toBeVisible();
  });

  it("shows empty state with empty array", async () => {
    render(AmbulatoryGlucoseProfile, { averagedStats: [] });

    await expect.element(page.getByText("No pattern data")).toBeVisible();
    await expect
      .element(page.getByText("Need more readings to show your typical day"))
      .toBeVisible();
  });

  it("renders chart when data is provided", async () => {
    const stats = makeStats([0, 6, 12, 18]);

    render(AmbulatoryGlucoseProfile, {
      averagedStats: stats,
      thresholds: { targetBottom: 70, targetTop: 180 },
    });

    await expect.element(page.getByTestId("agp-chart")).toBeVisible();
    await expect
      .element(page.getByText("No pattern data"))
      .not.toBeInTheDocument();
  });

  describe("thresholds", () => {
    beforeEach(() => {
      realtime.chartThresholds = null;
    });

    it("draws no target range when none is served", async () => {
      render(AmbulatoryGlucoseProfile, {
        averagedStats: makeStats([0, 6, 12, 18]),
      });

      await expect
        .element(page.getByText(/Target range/))
        .not.toBeInTheDocument();
      await expect.element(page.getByText(/^Low \d/)).not.toBeInTheDocument();
      await expect
        .element(page.getByTestId("agp-chart"))
        .toHaveAttribute("data-y-max", "400");
    });

    it("draws the served range, not the tenant's chart thresholds", async () => {
      realtime.chartThresholds = {
        veryLow: 60,
        low: 80,
        high: 160,
        veryHigh: 220,
        glucoseYMax: 300,
      };

      render(AmbulatoryGlucoseProfile, {
        averagedStats: makeStats([0, 6, 12, 18]),
        thresholds: { targetBottom: 63, targetTop: 140 },
      });

      await expect.element(page.getByText("Low 63")).toBeVisible();
      await expect.element(page.getByText("High 140")).toBeVisible();
      await expect
        .element(page.getByText(/Consensus target range 63\D+140/))
        .toBeVisible();
      await expect
        .element(page.getByTestId("agp-chart"))
        .toHaveAttribute("data-y-max", "300");
    });

    it("overlays the person's own targets beside the consensus range, keyed in the legend", async () => {
      realtime.chartThresholds = {
        veryLow: 54,
        low: 80,
        high: 160,
        veryHigh: 250,
        glucoseYMax: 300,
        targetLow: 90,
        targetHigh: 150,
      };

      render(AmbulatoryGlucoseProfile, {
        averagedStats: makeStats([0, 6, 12, 18]),
        thresholds: { targetBottom: 70, targetTop: 180 },
      });

      await expect.element(page.getByText("Low 70")).toBeVisible();
      await expect.element(page.getByText("High 180")).toBeVisible();
      await expect.element(page.getByText("Your low 90")).toBeVisible();
      await expect.element(page.getByText("Your high 150")).toBeVisible();
      await expect
        .element(page.getByText(/Consensus target range 70\D+180/))
        .toBeVisible();
      await expect
        .element(page.getByText(/Your target range 90\D+150/))
        .toBeVisible();
    });

    it("draws no overlay when the person has no targets, and does not invent one from the alarm thresholds", async () => {
      realtime.chartThresholds = {
        veryLow: 54,
        low: 80,
        high: 160,
        veryHigh: 250,
        glucoseYMax: 300,
      };

      render(AmbulatoryGlucoseProfile, {
        averagedStats: makeStats([0, 6, 12, 18]),
        thresholds: { targetBottom: 70, targetTop: 180 },
      });

      await expect.element(page.getByText("Low 70")).toBeVisible();
      await expect
        .element(page.getByText(/Your (low|high|target)/))
        .not.toBeInTheDocument();
    });
  });
});
