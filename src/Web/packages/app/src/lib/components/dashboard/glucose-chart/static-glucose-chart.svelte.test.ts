import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { GlucoseChart, transformChartData } from "@nocturne/charts";
import { glucoseChartLabels } from "./chart-labels.svelte";

const start = Date.UTC(2026, 9, 29, 6);
const HOUR = 60 * 60 * 1000;

/**
 * The package's chart drawn from props alone: no realtime store, no remote function and no app
 * context, as a host outside the app would draw it.
 */
describe("@nocturne/charts GlucoseChart", () => {
  it("draws the plot and the legend from data and labels", async () => {
    const data = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      thresholds: { glucoseYMax: 300 },
      iobSeries: [
        { timestamp: start, value: 1 },
        { timestamp: start + HOUR, value: 1 },
      ],
      cobSeries: [
        { timestamp: start, value: 30 },
        { timestamp: start + HOUR, value: 30 },
      ],
      glucoseData: Array.from({ length: 36 }, (_, i) => ({
        time: start + i * 5 * 60 * 1000,
        sgv: 90 + i * 5,
      })),
      bolusMarkers: [{ time: start + HOUR, insulin: 2.5, treatmentId: "b1" }],
      carbMarkers: [{ time: start + 2 * HOUR, carbs: 40, treatmentId: "c1" }],
    });

    const { container } = render(GlucoseChart, {
      data,
      xDomain: { from: new Date(start), to: new Date(start + 3 * HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      heightClass: "h-[400px] w-[600px]",
    });

    await expect.element(page.getByTestId("glucose-plot")).toBeVisible();
    await expect.element(page.getByText("In range")).toBeVisible();
    await expect.element(page.getByText("High", { exact: true })).toBeVisible();
    await expect.element(page.getByText("2.5U")).toBeInTheDocument();
    await expect.element(page.getByText("40g")).toBeInTheDocument();
    expect(container.querySelector("path.fill-iob-basal\\/60")).toBeNull();
    expect(container.querySelector("path.fill-carbs\\/40")).toBeNull();
  });

  const glucoseData = Array.from({ length: 12 }, (_, i) => ({
    time: start + i * 5 * 60 * 1000,
    sgv: 100 + i * 5,
  }));

  function drawn(overrides: Partial<Parameters<typeof transformChartData>[0]>) {
    const data = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData,
      ...overrides,
    });
    return render(GlucoseChart, {
      data,
      xDomain: { from: new Date(start), to: new Date(start + HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      heightClass: "h-[400px] w-[600px]",
    });
  }

  const trackLabels = (container: HTMLElement) =>
    [...container.querySelectorAll("svg text")].map((t) => t.textContent?.trim());

  it("draws no glucose lane until the server sends the glucose ceiling", async () => {
    const { container } = drawn({});

    await expect.element(page.getByTestId("glucose-plot")).toBeInTheDocument();
    expect(container.querySelector('[data-testid="glucose-plot"] svg')).toBeNull();
  });

  it("draws the glucose lane once the ceiling is there", async () => {
    const { container } = drawn({ thresholds: { glucoseYMax: 300 } });

    await expect
      .poll(() => container.querySelector('[data-testid="glucose-plot"] svg'))
      .not.toBeNull();
  });

  const lanes = {
    thresholds: { glucoseYMax: 300 },
    basalSeries: [{ timestamp: start, rate: 0.8 }],
    iobSeries: [{ timestamp: start, value: 0 }],
  };

  it("draws no basal or IOB lane for the empty ranges a reader without treatments.read is sent", async () => {
    const { container } = drawn(lanes);

    await expect
      .poll(() => container.querySelector('[data-testid="glucose-plot"] svg'))
      .not.toBeNull();
    const labels = trackLabels(container);
    expect(labels).not.toContain(glucoseChartLabels().basal);
    expect(labels).not.toContain(glucoseChartLabels().iobCob);
  });

  it("draws the basal and IOB lanes for ranges the server sent", async () => {
    const { container } = drawn({
      ...lanes,
      maxBasalRate: 1.5,
      maxIob: 2,
      minIob: 0,
    });

    await expect.poll(() => trackLabels(container)).toContain(glucoseChartLabels().basal);
    expect(trackLabels(container)).toContain(glucoseChartLabels().iobCob);
  });
});
