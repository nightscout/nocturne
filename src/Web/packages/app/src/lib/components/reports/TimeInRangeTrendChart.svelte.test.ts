import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { TrendBucketSize, type TimeInRangeTrendBucket } from "#lib/api/index.js";
import { applyPreferences } from "#lib/stores/appearance-store.svelte.js";
import TimeInRangeTrendChart from "./TimeInRangeTrendChart.svelte";

// The stubs print what each part receives, as BasalBolusRatioChart.svelte.test.ts explains.
vi.mock("layerchart", async (importOriginal) => {
  const Part = (await import("./ChartPartStub.test.svelte")).default;
  return {
    ...(await importOriginal<typeof import("layerchart")>()),
    BarChart: (await import("./BarChartStub.test.svelte")).default,
    Bars: (await import("./BarsStub.test.svelte")).default,
    Spline: Part,
    Points: Part,
    Axis: Part,
    Tooltip: { Root: Part, Header: Part, List: Part, Item: Part, Separator: Part },
  };
});

const bucket = (over: Partial<TimeInRangeTrendBucket> = {}): TimeInRangeTrendBucket => ({
  firstDay: "2026-10-01",
  lastDay: "2026-10-31",
  isInProgress: false,
  isLowCoverage: false,
  coveragePercent: 93.4,
  timeInRange: { veryLow: 0.4, low: 2.6, target: 71.5, high: 20.2, veryHigh: 5.3 },
  coefficientOfVariation: 34.2,
  standardDeviation: 54,
  ...over,
});

const show = (...buckets: TimeInRangeTrendBucket[]) =>
  render(TimeInRangeTrendChart, { props: { buckets, bucketSize: TrendBucketSize.Month } });

afterEach(() => applyPreferences({ glucoseUnits: "mg/dl" }));

describe("TimeInRangeTrendChart", () => {
  it("draws the variability on its own axis, scaled to the percent axis of the bars", async () => {
    await show(bucket({ coefficientOfVariation: 25 }), bucket({ coefficientOfVariation: 40 }));

    await expect.element(page.getByTestId("bar-chart")).toHaveAttribute("data-y-domain", "0,100");
    await expect.element(page.getByTestId("axis")).toMatchTextContent("CV 50");
    await expect.element(page.getByTestId("mark").first()).toMatchTextContent("50,80");
  });

  it("raises the variability axis above a value over 50%", async () => {
    await show(bucket({ coefficientOfVariation: 57 }));

    await expect.element(page.getByTestId("axis")).toMatchTextContent("CV 60");
  });

  it("gives the served figures of a bar in its tooltip", async () => {
    await show(bucket());

    for (const text of [
      "October 2026",
      "Very low: 0.4%",
      "Low: 2.6%",
      "In range: 71.5%",
      "High: 20.2%",
      "Very high: 5.3%",
      "CV: 34.2%",
      "SD: 54 mg/dL",
      "Time with readings: 93%",
    ]) {
      await expect.element(page.getByText(text, { exact: true })).toBeInTheDocument();
    }
  });

  it("gives the SD in the viewer's unit", async () => {
    applyPreferences({ glucoseUnits: "mmol" });
    await show(bucket());

    await expect.element(page.getByText("SD: 3.0 mmol/L", { exact: true })).toBeInTheDocument();
  });

  it("marks only the bars with missing readings and the one that is not finished", async () => {
    await show(
      bucket(),
      bucket({ firstDay: "2026-11-01", isLowCoverage: true }),
      bucket({ firstDay: "2026-12-01", isInProgress: true })
    );

    await expect.element(page.getByTestId("bars").nth(0)).toMatchTextContent("2026-11-01");
    await expect.element(page.getByTestId("bars").nth(1)).toMatchTextContent("2026-12-01");
    await expect.element(page.getByText(/^A faded bar/)).toBeVisible();
    await expect
      .element(page.getByText("dashed outline (December 2026) is not finished"))
      .toBeVisible();
  });

  it("explains no mark that no bar has", async () => {
    await show(bucket());

    await expect.element(page.getByText("Coefficient of variation (CV)")).toBeVisible();
    await expect.element(page.getByText(/^A faded bar/)).not.toBeInTheDocument();
    await expect.element(page.getByText(/dashed outline/)).not.toBeInTheDocument();
  });

  it("says that a bar without readings has none, and gives it no figures", async () => {
    await show(
      bucket({
        timeInRange: undefined,
        coveragePercent: 0,
        coefficientOfVariation: undefined,
        standardDeviation: undefined,
      })
    );

    await expect
      .element(page.getByText("Time with readings: 0%", { exact: true }))
      .toBeInTheDocument();
    await expect.element(page.getByText(/^In range:/)).not.toBeInTheDocument();
    await expect.element(page.getByText(/^CV:/)).not.toBeInTheDocument();
  });
});
