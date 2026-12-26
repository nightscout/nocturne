import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, describe, it, expect } from "vitest";
import { SensorRangeSide, type SiteChangeImpactAnalysis } from "#lib/api/index.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import Harness from "./SiteChangeImpactNarrowHarness.test.svelte";

const analysis = (
  hoursBefore: number,
  hoursAfter: number,
  percentile90 = 150
): SiteChangeImpactAnalysis => ({
  hasSufficientData: true,
  siteChangeCount: 5,
  hoursBeforeChange: hoursBefore,
  hoursAfterChange: hoursAfter,
  dataPoints: Array.from({ length: hoursBefore + hoursAfter + 1 }, (_, i) => ({
    minutesFromChange: (i - hoursBefore) * 60,
    averageGlucose: 120,
    medianGlucose: 120,
    stdDev: 10,
    count: 5,
    percentile10: 90,
    percentile25: 105,
    percentile75: 135,
    percentile90,
  })),
});

describe("SiteChangeImpactChart x axis", () => {
  it.each([260, 340, 480])("keeps the Site Change label at %ipx wide", async (width) => {
    await render(Harness, { props: { analysis: analysis(12, 24), width } });

    await expect.element(page.getByText("Site change", { exact: true })).toBeVisible();
  });
});

describe("SiteChangeImpactChart without enough site changes", () => {
  const none: SiteChangeImpactAnalysis = { hasSufficientData: false, siteChangeCount: 0 };

  it("says how many it found", async () => {
    await render(Harness, { props: { analysis: none, width: 480 } });

    await expect.element(page.getByText("Currently found: 0")).toBeVisible();
  });

  it("does not report a count to a reader whose access leaves them out", async () => {
    await render(Harness, { props: { analysis: none, width: 480, canReadSiteChanges: false } });

    await expect.element(page.getByText("Site changes hidden")).toBeVisible();
    expect(page.getByText("Currently found").query()).toBeNull();
  });
});

describe("SiteChangeImpactChart glucose axis", () => {
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  const ticks = (container: HTMLElement) =>
    [...container.querySelectorAll(".lc-axis-tick-label")]
      .map((tick) => tick.textContent?.trim() ?? "")
      .filter((tick) => /^\d+$/.test(tick))
      .map(Number);

  it.each([
    [150, 280],
    [480, 500],
  ])("holds a 90th percentile of %i", async (percentile90, highest) => {
    const { container } = await render(Harness, {
      props: { analysis: analysis(12, 24, percentile90), width: 480 },
    });

    await expect.poll(() => Math.max(...ticks(container))).toBe(highest);
  });

  it.each([
    [150, 14],
    [540, 30],
  ])("holds a 90th percentile of %i mg/dL in mmol/L", async (percentile90, highest) => {
    glucoseUnits.current = "mmol";
    const { container } = await render(Harness, {
      props: { analysis: analysis(12, 24, percentile90), width: 480 },
    });

    await expect.poll(() => Math.max(...ticks(container))).toBe(highest);
  });
});

describe("SiteChangeImpactChart summary", () => {
  it("describes the chart for a screen reader", async () => {
    await render(Harness, { props: { analysis: analysis(12, 24), width: 480 } });

    await expect
      .element(page.getByTestId("chart-summary"))
      .toMatchTextContent(/glucose around a site change/);
  });
});

describe("SiteChangeImpactChart with readings past the range of the sensor", () => {
  const { Above } = SensorRangeSide;
  const past = (): SiteChangeImpactAnalysis => {
    const site = analysis(12, 24);
    return {
      ...site,
      dataPoints: site.dataPoints!.map((point) => ({
        ...point,
        percentile90: 401,
        outsideSensorRange: { p90: Above },
      })),
      summary: {
        avgGlucoseBeforeChange: 150,
        avgGlucoseAfterChange: 190,
        timeInRangeBeforeChange: 60,
        timeInRangeAfterChange: 50,
        afterOutsideSensorRange: { belowPercent: 0, abovePercent: 12 },
      },
    };
  };

  it("marks only the average that rests on them, and says how many there are", async () => {
    await render(Harness, { props: { analysis: past(), width: 480 } });

    await expect.element(page.getByText("≈190")).toBeVisible();
    await expect.element(page.getByText("150", { exact: true })).toBeVisible();
    await expect.element(page.getByText("After the site change")).toBeVisible();
    expect(page.getByText("Before the site change").query()).toBeNull();
    expect(page.getByTestId("sensor-range-note").elements()).toHaveLength(1);
  });

  it("says HIGH in the tooltip for a percentile that is a stand-in, and the number for the others", async () => {
    const { container } = await render(Harness, { props: { analysis: past(), width: 480 } });

    await expect.poll(() => container.querySelector(".lc-tooltip-context")).not.toBeNull();
    await userEvent.hover(container.querySelector(".lc-tooltip-context")!);
    await expect.element(page.getByText("HIGH", { exact: true })).toBeVisible();
    await expect.element(page.getByText("90th percentile", { exact: true })).toBeVisible();
    await expect.element(page.getByText("135", { exact: true })).toBeVisible();
    expect(page.getByText("401", { exact: true }).query()).toBeNull();
  });
});
