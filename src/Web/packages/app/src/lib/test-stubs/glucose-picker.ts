import { page } from "vitest/browser";
import { expect } from "vitest";

const day = (date: string, ...readings: number[]) => ({
  date,
  entries: readings.map((mgdl, i) => ({
    mills: new Date(`${date}T00:00:00`).getTime() + i * 3_600_000,
    mgdl,
  })),
});

/** January 2000 with a calm day on the 10th, rising 50 mg/dL, and a peak on the 11th, rising 280. */
export const CALM_AND_PEAK = {
  months: [{ days: [day("2000-01-10", 100, 150), day("2000-01-11", 100, 380)] }],
};

const traceHeight = (dayName: RegExp) =>
  page
    .getByRole("button", { name: dayName })
    .element()
    .querySelector<SVGGraphicsElement>("path.lc-area-line")!
    .getBBox().height;

/** Holds the traces of {@link CALM_AND_PEAK} in `container` to one scale. */
export async function expectOneGlucoseAxis(container: HTMLElement): Promise<void> {
  await expect.poll(() => container.querySelectorAll("path.lc-area-line")).toHaveLength(2);
  const calm = traceHeight(/January 10, 2000/);
  const peak = traceHeight(/January 11, 2000/);
  expect(peak / calm).toBeCloseTo(280 / 50, 0);
}
