import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import ScheduledBasalRateChartHarness from "./ScheduledBasalRateChartHarness.test.svelte";

/** The left and right edge of the drawn area, as fractions of the plot. */
async function areaSpan(entries: { timeAsSeconds: number; value: number }[]) {
  const { container } = await render(ScheduledBasalRateChartHarness, { props: { entries } });
  await expect
    .poll(() => container.querySelector("path.lc-area-path")?.getAttribute("d") ?? "")
    .toMatch(/L/);
  const area = container.querySelector<SVGPathElement>("path.lc-area-path")!.getBBox();
  const plot = container.querySelector("svg")!.getBoundingClientRect().width - 40;
  return { left: area.x / plot, right: (area.x + area.width) / plot };
}

describe("ScheduledBasalRateChart", () => {
  it.each([
    { name: "one rate", entries: [{ timeAsSeconds: 0, value: 0.8 }] },
    {
      name: "several rates",
      entries: [
        { timeAsSeconds: 0, value: 0.9 },
        { timeAsSeconds: 21600, value: 0.9 },
        { timeAsSeconds: 79200, value: 0.5 },
      ],
    },
  ])("fills the whole day for a schedule with $name", async ({ entries }) => {
    const { left, right } = await areaSpan(entries);

    expect(left).toBeCloseTo(0, 2);
    expect(right).toBeCloseTo(1, 2);
  });
});
