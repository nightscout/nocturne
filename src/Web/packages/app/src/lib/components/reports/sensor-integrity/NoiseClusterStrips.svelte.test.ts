import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import NoiseClusterStrips from "./NoiseClusterStrips.svelte";
import type { DayBucket } from "./buckets";

const day = (dateMs: number, readings: number[]): DayBucket => ({
  dateMs,
  label: `Day ${dateMs}`,
  points: readings.map((y, i) => ({ x: 120 * (i + 1), y })),
  bands: [],
  hypos: [],
  clusterCount: 0,
});

describe("NoiseClusterStrips", () => {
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

  it("draws nothing for days with no readings", async () => {
    const { container } = await render(NoiseClusterStrips, { buckets: [day(1, [])] });

    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(container.querySelector("svg path.fill-none")).toBeNull();
  });
});
