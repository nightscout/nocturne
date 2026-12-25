import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import GlucoseResponseChart from "./GlucoseResponseChart.svelte";

const base = new Date("2026-01-01T12:00:00Z").getTime();
const reading = (minutes: number, startsRun = false) => ({
  time: new Date(base + minutes * 60_000),
  sgv: 100 + minutes,
  color: "",
  startsRun,
});

const moveCommands = (container: HTMLElement) =>
  Array.from(container.querySelectorAll("path.stroke-glucose-in-range")).map(
    (path) => (path.getAttribute("d")?.match(/M/g) ?? []).length
  );

const draw = (glucoseData: ReturnType<typeof reading>[]) =>
  render(GlucoseResponseChart, {
    glucoseData,
    centerTime: new Date(base + 30 * 60_000),
    thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 },
    glucoseUnits: "mg/dl",
  });

describe("GlucoseResponseChart line", () => {
  it("draws one segment through readings with no run start", async () => {
    const { container } = await draw([reading(0), reading(5), reading(10), reading(15)]);

    await expect.poll(() => moveCommands(container)).toEqual([1]);
  });

  it("splits the line at a reading that starts a run", async () => {
    const { container } = await draw([reading(0), reading(5), reading(60, true), reading(65)]);

    await expect.poll(() => moveCommands(container)).toEqual([2]);
  });
});

describe("GlucoseResponseChart peak and nadir", () => {
  it("names a reading past the sensor's range with the word", async () => {
    const { container } = await render(GlucoseResponseChart, {
      glucoseData: [
        { ...reading(0), sgv: 401, outsideSensorRange: "Above" },
        { ...reading(5), sgv: 120 },
        { ...reading(10), sgv: 39, outsideSensorRange: "Below" },
      ],
      centerTime: new Date(base),
      thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 },
      glucoseUnits: "mg/dl",
    });

    await expect.poll(() => container.textContent).toContain("HIGH");
    expect(container.textContent).toContain("LOW");
    expect(container.textContent).not.toMatch(/401|39/);
  });
});

describe("GlucoseResponseChart forecast", () => {
  const forecast = (isEstimate: boolean, values: number[]) =>
    render(GlucoseResponseChart, {
      glucoseData: [reading(0), reading(5)],
      centerTime: new Date(base),
      thresholds: null,
      predictionData: {
        timestamp: new Date(base),
        isEstimate,
        curves: {
          main: values.map((value, i) => ({ timestamp: base + (i + 1) * 300_000, value })),
          iobOnly: [],
          uam: [],
          cob: [],
          zeroTemp: [],
        },
      } as never,
    });
  const mark = (container: HTMLElement) =>
    container.querySelector("[data-testid=forecast-estimate]")?.textContent?.trim();

  it("is named an estimate when it starts from a reading past the sensor's range", async () => {
    const { container } = await forecast(true, [120, 130]);
    await expect.poll(() => mark(container)).toBe("Forecast (estimate)");
  });

  it.each([
    [false, [120, 130]],
    [true, []],
  ])("has no such name when the mark is %s and the curve is %j", async (isEstimate, values) => {
    const { container } = await forecast(isEstimate, values);
    await expect.poll(() => container.querySelectorAll("circle, path").length).toBeGreaterThan(0);
    expect(mark(container)).toBeUndefined();
  });
});

describe("GlucoseResponseChart axis", () => {
  const ticks = (container: HTMLElement) =>
    Array.from(container.querySelectorAll(".lc-axis-tick-label"))
      .map((tick) => tick.textContent?.trim() ?? "")
      .filter((tick) => /^\d+$/.test(tick))
      .map(Number);

  const forecastTo = (peak: number) => ({
    timestamp: new Date(base),
    curves: {
      main: [0, 15, 30].map((minutes, i) => ({
        timestamp: base + minutes * 60_000,
        value: [120, (120 + peak) / 2, peak][i],
      })),
      iobOnly: [],
      uam: [],
      cob: [],
      zeroTemp: [],
    },
  });

  const drawWith = (predictionData: unknown) =>
    render(GlucoseResponseChart, {
      glucoseData: [reading(0), reading(15), reading(30)],
      centerTime: new Date(base + 15 * 60_000),
      predictionData: predictionData as never,
      thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 },
      glucoseUnits: "mg/dl",
    });

  it("holds a forecast above the readings, on the axis every glucose chart shares", async () => {
    const { container } = await drawWith(forecastTo(480));

    await expect.poll(() => Math.max(...ticks(container))).toBe(500);
  });

  it("ends at the shared floor when the readings and forecast stay below it", async () => {
    const { container } = await drawWith(forecastTo(150));

    await expect.poll(() => Math.max(...ticks(container))).toBe(250);
  });
});

describe("GlucoseResponseChart limits", () => {
  const props = {
    glucoseData: [reading(0), reading(15)],
    centerTime: new Date(base),
    glucoseUnits: "mg/dl" as const,
  };

  it("draws the limits and a coloured line only once the thresholds are known", async () => {
    const { container, rerender } = await render(GlucoseResponseChart, {
      ...props,
      thresholds: null,
    });

    await expect.poll(() => container.querySelector("path.stroke-muted-foreground")).not.toBeNull();
    expect(container.querySelector('[class*="stroke-glucose"]')).toBeNull();

    await rerender({ thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 } });
    await expect.poll(() => container.querySelector("path.stroke-glucose-in-range")).not.toBeNull();
    expect(container.querySelector('[class*="stroke-glucose-high"]')).not.toBeNull();
    expect(container.querySelector('[class*="stroke-glucose-low"]')).not.toBeNull();
  });
});
