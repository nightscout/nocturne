import { render } from "vitest-browser-svelte";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { resolveChartThresholds, type ChartThresholds } from "@nocturne/charts/core";
import NoiseClusterStrips from "./NoiseClusterStrips.svelte";
import NoiseDayChart from "./NoiseDayChart.svelte";
import type { DayBucket } from "./buckets";

const tenant = vi.hoisted(() => ({ thresholds: null as ChartThresholds | null }));
vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  tenantChartThresholds: () => ({
    get current() {
      return tenant.thresholds;
    },
  }),
}));

const day = (dateMs: number, readings: number[], runStarts: number[] = []): DayBucket => ({
  dateMs,
  label: `Day ${dateMs}`,
  points: readings.map((y, i) => ({
    time: new Date(120 * 60_000 * (i + 1)),
    startsRun: runStarts.includes(i),
    x: 120 * (i + 1),
    y,
  })),
  bands: [],
  hypos: [],
  clusterCount: 0,
});

const referenceLines = (container: HTMLElement) =>
  container.querySelectorAll('svg line[class*="stroke-muted-foreground/25"]').length;

describe("NoiseClusterStrips", () => {
  beforeEach(() => {
    tenant.thresholds = null;
  });

  it.each([
    ["strip", NoiseClusterStrips, { buckets: [day(1, [100, 150])] }],
    ["day chart", NoiseDayChart, { bucket: day(1, [100, 150]), detailed: true }],
  ] as const)(
    "draws the low and high lines of the %s only once they are known",
    async (_, component, props) => {
      const unknown = await render(component as typeof NoiseDayChart, props as never);
      await expect
        .poll(() => unknown.container.querySelectorAll("svg path.fill-none").length)
        .toBe(1);
      expect(referenceLines(unknown.container)).toBe(0);
      await unknown.unmount();

      tenant.thresholds = resolveChartThresholds({ low: 80, high: 160 });
      const known = await render(component as typeof NoiseDayChart, props as never);
      await expect.poll(() => referenceLines(known.container)).toBe(2);
    }
  );

  it("draws every day against one ceiling, with no therapy state in the store", async () => {
    const { container } = await render(NoiseClusterStrips, {
      buckets: [day(1, [100, 150]), day(2, [100, 380])],
    });

    await expect.poll(() => container.querySelectorAll("svg path.fill-none").length).toBe(2);
    const [first, second] = [...container.querySelectorAll("svg path.fill-none")].map(
      (line) => (line as SVGGraphicsElement).getBBox().height
    );

    expect(second / first).toBeCloseTo((380 - 100) / (150 - 100), 1);
  });

  it.each([
    ["strip", false, 1],
    ["day chart", true, 5],
  ])(
    "breaks the line of the %s at a gap, with a dot for a reading alone",
    async (_, detailed, dots) => {
      const { container } = await render(NoiseDayChart, {
        bucket: day(1, [100, 150, 120, 130, 140], [2, 3]),
        detailed,
      });

      await expect.poll(() => container.querySelectorAll("svg path.fill-none").length).toBe(1);
      const path = container.querySelector("svg path.fill-none")?.getAttribute("d") ?? "";
      // Two runs of two readings, and the lone reading, which a line cannot show.
      const drawnRuns = path.split("M").filter((run) => /[LC]/.test(run));
      expect(drawnRuns).toHaveLength(2);
      expect(container.querySelectorAll("svg circle")).toHaveLength(dots);
    }
  );

  it("draws dots for a run of a strip whose line is too short to see", async () => {
    const strip = day(1, [100, 150, 60, 120], [2]);
    const second = strip.points[2];
    strip.points[3] = {
      time: new Date(second.time.getTime() + 60_000),
      startsRun: false,
      x: second.x + 1,
      y: 120,
    };
    const { container } = await render(NoiseDayChart, { bucket: strip });

    await expect.poll(() => container.querySelectorAll("svg circle").length).toBe(2);
  });

  it("draws nothing for days with no readings", async () => {
    const { container } = await render(NoiseClusterStrips, { buckets: [day(1, [])] });

    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(container.querySelector("svg path.fill-none")).toBeNull();
  });
});
