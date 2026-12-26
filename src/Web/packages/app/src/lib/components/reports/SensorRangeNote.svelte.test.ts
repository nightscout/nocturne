import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import SensorRangeNote from "./SensorRangeNote.svelte";

const text = async (belowPercent: number, abovePercent: number) =>
  (await render(SensorRangeNote, { share: { belowPercent, abovePercent } })).container.textContent
    ?.replace(/\s+/g, " ")
    .trim();

const ESTIMATES = "Figures from these readings, such as the average, are estimates.";

describe("SensorRangeNote", () => {
  it("says how much of the time was past each side of the sensor's range", async () => {
    expect(await text(1.25, 8)).toBe(
      `The sensor showed LOW for 1.3% and HIGH for 8.0% of the time. ${ESTIMATES}`
    );
    expect(await text(2, 0)).toBe(`The sensor showed LOW for 2.0% of the time. ${ESTIMATES}`);
    expect(await text(0, 3)).toBe(`The sensor showed HIGH for 3.0% of the time. ${ESTIMATES}`);
  });

  it("never writes a share that is not zero as zero", async () => {
    expect(await text(0, 0.02)).toContain("HIGH for <0.1% of the time");
  });

  it("says that a share is one of the readings", async () => {
    const { container } = await render(SensorRangeNote, {
      share: { belowPercent: 0, abovePercent: 3 },
      ofReadings: true,
    });
    expect(container.textContent?.replace(/\s+/g, " ")).toContain(
      "The sensor showed HIGH for 3.0% of the readings."
    );
  });

  it("says nothing when no reading was past the range", async () => {
    const { container } = await render(SensorRangeNote, { share: undefined });
    expect(container.textContent?.trim()).toBe("");
  });
});
