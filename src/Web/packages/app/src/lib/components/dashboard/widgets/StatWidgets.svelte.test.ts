import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import {
  GlycemicVariabilityStatus,
  SensorRangeSide,
  StatisticsPart,
  TimeZoneUnavailableReason,
} from "#lib/api/index.js";
import { deferredQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { page as pageState } from "$app/state";
import { reactiveFields } from "#lib/test-stubs/reactive-fields.svelte.js";

const statistics = vi.hoisted(() => ({
  resolve: (_stats: unknown) => {},
  failure: undefined as unknown,
  reads: 0,
}));
const store = reactiveFields({});

vi.mock("#lib/stores/realtime-store.svelte.js", async () => {
  const { tenantThresholds } = await import("#lib/test-stubs/tenant-thresholds.js");
  return {
    getRealtimeStore: () => store,
    tryGetRealtimeStore: () => store,
    tenantChartThresholds: tenantThresholds(),
  };
});
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getMultiPeriodStatistics: () => {
    statistics.reads++;
    if (statistics.failure) return remoteQueryError(statistics.failure);
    const held = deferredQuery<unknown>();
    statistics.resolve = held.settle;
    return held.query;
  },
}));

import { afterHydration } from "#lib/utils/after-hydration.js";
import { openDocument, silentPulse } from "#lib/test-utils/document-pulse.js";
import { ARRIVAL_LIMIT_MS, type DocumentPulse } from "#lib/utils/served-with-document.js";
import WithTooltipProvider from "#lib/test-stubs/WithTooltipProvider.test-stub.svelte";
import WidgetContainerHarness from "./WidgetContainerHarness.test.svelte";
import TirChartWidget from "./TirChartWidget.svelte";
import TddWidget from "./TddWidget.svelte";
import DailySummaryWidget from "./DailySummaryWidget.svelte";

const stats = {
  lastDay: {
    entryCount: 288,
    analytics: {
      basicStats: { count: 288, mean: 144, min: 60, max: 260 },
      glycemicVariability: {
        coefficientOfVariation: 40,
        coefficientOfVariationStatus: GlycemicVariabilityStatus.Moderate,
      },
      timeInRange: {
        percentages: { veryLow: 1, low: 3, target: 70, high: 20, veryHigh: 6 },
      },
    },
    insulinDelivery: {
      manualBolusPerDay: 18,
      automaticBolusPerDay: 0,
      totalBasalPerDay: 22,
      tdd: 40,
    },
    treatmentSummary: { dailyCarbs: 120 },
  },
  last90Days: {
    periodDays: 90,
    entryCount: 25000,
    analytics: {
      timeInRange: {
        percentages: { veryLow: 1, low: 2, target: 68, high: 22, veryHigh: 7 },
      },
    },
    insulinDelivery: {
      manualBolusPerDay: 16,
      automaticBolusPerDay: 0,
      totalBasalPerDay: 24,
      tdd: 40,
    },
    treatmentSummary: { dailyCarbs: 111 },
  },
};

const withMicroboluses = structuredClone(stats);
withMicroboluses.lastDay.insulinDelivery.automaticBolusPerDay = 6;
withMicroboluses.last90Days.insulinDelivery.automaticBolusPerDay = 5;

const unreliable = { meetsReliabilityCriteria: false, daysOfData: 1, recommendedMinimumDays: 14 };
const withoutZone = {
  lastDay: {
    ...stats.lastDay,
    reliability: unreliable,
    analytics: {
      ...stats.lastDay.analytics,
      timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
    },
  },
  last90Days: { ...stats.last90Days, reliability: unreliable },
};

const cellHeight = (container: HTMLElement) =>
  container.querySelector("section")!.getBoundingClientRect().height;

describe("stat widgets", () => {
  afterEach(() => {
    statistics.failure = undefined;
    statistics.reads = 0;
    pageState.data = {};
  });

  describe("in a document that came with statistics", () => {
    const show = async (
      served: unknown,
      servedAt = Date.now(),
      pulse: DocumentPulse = silentPulse
    ) => {
      pageState.data = { statistics: served, servedAt, pulse };
      await render(WidgetContainerHarness, { props: { component: TddWidget, wide: true } });
    };
    const total = () => page.getByText("40.0", { exact: true });

    it("shows them and reads none", async () => {
      await show(stats);

      await expect.element(total()).toBeVisible();
      expect(statistics.reads).toBe(0);
    });

    it("waits for the ones still on their way", async () => {
      let arrive: (stats: unknown) => void = () => {};
      await show(new Promise((resolve) => (arrive = resolve)));
      expect(total().elements()).toHaveLength(0);

      arrive(stats);

      await expect.element(total()).toBeVisible();
      expect(statistics.reads).toBe(0);
    });

    it.each([
      ["the server could not read them", () => Promise.resolve(null)],
      ["the stream failed", () => Promise.reject(new Error("cut"))],
    ])("reads them when %s", async (_name, served) => {
      await show(served());
      await vi.waitFor(() => expect(statistics.reads).toBe(1));

      statistics.resolve(stats);

      await expect.element(total()).toBeVisible();
    });

    it("reads them when the connection dropped before they came", async () => {
      // Work an earlier test left queued would get a fake timer and hold the queue for good.
      await new Promise<void>((resolve) => afterHydration(resolve));
      vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
      try {
        await show(new Promise(() => {}));
        await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS);

        expect(statistics.reads).toBe(1);
      } finally {
        vi.useRealTimers();
      }
    });

    it("does not read them while the server says that it still does", async () => {
      await new Promise<void>((resolve) => afterHydration(resolve));
      vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
      try {
        const { pulse, outlastLimit } = openDocument();
        await show(new Promise(() => {}), Date.now(), pulse);
        await outlastLimit();

        expect(statistics.reads).toBe(0);
      } finally {
        vi.useRealTimers();
      }
    });

    it("replaces the ones of an old document, as a restored tab shows", async () => {
      await show(stats, Date.now() - 86_400_000);

      await vi.waitFor(() => expect(statistics.reads).toBe(1));
      expect(total().elements()).toHaveLength(0);
    });
  });

  it.each([
    ["Time in range", TirChartWidget, "in range", stats],
    ["Total daily dose", TddWidget, "Basal", stats],
    ["Total Daily Dose with microboluses", TddWidget, "Auto", withMicroboluses],
  ])(
    "%s keeps its height when its statistics arrive, in three columns and in one",
    async (_name, Widget, loadedText, data) => {
      for (const [width, wide] of [
        [1440, true],
        [375, false],
      ] as const) {
        await page.viewport(width, 900);
        const { container, unmount } = await render(WidgetContainerHarness, {
          props: { component: Widget, wide },
        });
        const skeletonHeight = cellHeight(container);

        statistics.resolve(data);
        await expect.element(page.getByText(loadedText, { exact: true })).toBeVisible();

        expect(cellHeight(container)).toBe(skeletonHeight);
        unmount();
      }
    }
  );

  it("Time in range draws a bar beside the other widgets and a column when they stack", async () => {
    for (const [width, wide] of [
      [1440, true],
      [375, false],
    ] as const) {
      await page.viewport(width, 900);
      const { container, unmount } = await render(WidgetContainerHarness, {
        props: { component: TirChartWidget, wide },
      });
      statistics.resolve(stats);
      await expect.element(page.getByText("in range", { exact: true })).toBeVisible();

      // The chart hydrates after the text beside it.
      const tallest = () =>
        Math.max(
          0,
          ...[...container.querySelectorAll("svg")]
            .filter((svg) => svg.checkVisibility())
            .map((svg) => svg.getBoundingClientRect().height)
        );
      await expect.poll(tallest).toBeGreaterThan(wide ? 0 : 100);
      if (wide) expect(tallest()).toBeLessThanOrEqual(24);
      await expect
        .poll(() =>
          page
            .getByText("1% Very low")
            .elements()
            .some((el) => el.checkVisibility())
        )
        .toBe(!wide);
      unmount();
    }
  });

  it("Time in range adds very low to low, and very high to high", async () => {
    await page.viewport(1440, 900);
    await render(TirChartWidget);
    statistics.resolve(stats);

    await expect.element(page.getByText("Below 4%", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Above 26%", { exact: true })).toBeVisible();
  });

  it("Time in range counts a single reading in the singular", async () => {
    await render(TirChartWidget);
    const single = structuredClone(stats);
    single.lastDay.entryCount = 1;
    single.lastDay.analytics.basicStats.count = 1;
    statistics.resolve(single);

    await expect.element(page.getByText("1 reading", { exact: true })).toBeVisible();
  });

  it("Total Daily Dose says for how many hours its basal has no schedule", async () => {
    await page.viewport(1440, 900);
    const missing = structuredClone(stats);
    Object.assign(missing.lastDay.insulinDelivery, { basalScheduleMissingHours: 6 });
    await render(TddWidget);
    statistics.resolve(missing);

    await expect.element(page.getByText("Basal schedule missing for 6 h")).toBeVisible();
  });

  it.each([
    ["very high", { veryHigh: 100 }, "Above 100%"],
    ["very low", { veryLow: 100 }, "Below 100%"],
  ])("Time in range shows its figures when every reading was %s", async (_name, part, shown) => {
    await page.viewport(1440, 900);
    const out = structuredClone(stats);
    const percentages = { veryLow: 0, low: 0, target: 0, high: 0, veryHigh: 0, ...part };
    out.lastDay.analytics.timeInRange.percentages = percentages;
    out.last90Days.analytics.timeInRange.percentages = percentages;
    await render(TirChartWidget);
    statistics.resolve(out);

    await expect.element(page.getByText("0%", { exact: true }).last()).toBeVisible();
    await expect.element(page.getByText(shown, { exact: true })).toBeVisible();
    await page.getByRole("button", { name: "Last 24h" }).click();
    await expect.element(page.getByText(shown, { exact: true })).toBeVisible();
    expect(page.getByText(/No (90-day )?data available/).elements()).toHaveLength(0);
  });

  it("Total Daily Dose shows an Auto row only for accounts with automatic boluses", async () => {
    await page.viewport(1440, 900);
    const { unmount } = await render(TddWidget);
    statistics.resolve(stats);
    await expect.element(page.getByText("Basal", { exact: true })).toBeVisible();
    expect(
      page
        .getByText("Auto", { exact: true })
        .elements()
        .filter((el) => el.checkVisibility({ visibilityProperty: true }))
    ).toHaveLength(0);
    unmount();

    await render(TddWidget);
    statistics.resolve(withMicroboluses);
    await expect.element(page.getByText("Auto", { exact: true })).toBeVisible();
  });

  it.each([
    ["Time in range", TirChartWidget],
    ["Total daily dose", TddWidget],
  ])(
    "%s says days are UTC days only for the period whose data has no time zone",
    async (_name, Widget) => {
      await page.viewport(1440, 900);
      await render(WithTooltipProvider, { props: { component: Widget } });
      statistics.resolve(withoutZone);

      await expect.element(page.getByRole("button", { name: "Counted on UTC days" })).toBeVisible();
      await expect
        .element(page.getByText("Days of data are counted on UTC days."))
        .not.toBeInTheDocument();

      await page.getByRole("button", { name: "Last 24h" }).click();

      await expect.element(page.getByText("90-Day Avg", { exact: true })).toBeVisible();
      await expect
        .element(page.getByRole("button", { name: "Counted on UTC days" }))
        .not.toBeInTheDocument();
    }
  );

  it("Total Daily Dose labels its 24-hour view Last 24h", async () => {
    await page.viewport(1440, 900);
    await render(TddWidget);
    statistics.resolve(stats);

    await expect.element(page.getByRole("button", { name: "Last 24h" })).toBeVisible();
    await expect.element(page.getByText("Today", { exact: true })).not.toBeInTheDocument();
  });

  it("Total Daily Dose shows the backend's per-day figures as given, without dividing them", async () => {
    await page.viewport(1440, 900);
    await render(TddWidget);
    statistics.resolve(stats);

    await expect.element(page.getByText("18.0 U", { exact: true })).toBeVisible();
    await expect.element(page.getByText("22.0 U", { exact: true })).toBeVisible();
    await expect.element(page.getByText("120 g", { exact: true })).toBeVisible();

    await page.getByRole("button", { name: "Last 24h" }).click();

    await expect.element(page.getByText("16.0 U", { exact: true })).toBeVisible();
    await expect.element(page.getByText("24.0 U", { exact: true })).toBeVisible();
    await expect.element(page.getByText("111 g", { exact: true })).toBeVisible();
    await expect.element(page.getByText("40.0", { exact: true })).toBeVisible();
  });

  it("Last 24h summary keeps its height when its statistics arrive, in three columns and in one", async () => {
    for (const width of [1440, 375]) {
      await page.viewport(width, 900);
      const { container, unmount } = await render(DailySummaryWidget);
      const skeletonHeight = cellHeight(container);

      statistics.resolve(stats);
      await expect.element(page.getByText("readings")).toBeVisible();

      expect(cellHeight(container)).toBe(skeletonHeight);
      unmount();
    }
  });

  it("Last 24h summary shows the backend's figures as given, with no figure of its own", async () => {
    await page.viewport(1440, 900);
    await render(DailySummaryWidget);
    statistics.resolve(stats);

    await expect.element(page.getByText("144", { exact: true })).toBeVisible();
    await expect.element(page.getByText("↓ 60", { exact: true })).toBeVisible();
    await expect.element(page.getByText("↑ 260", { exact: true })).toBeVisible();
    await expect.element(page.getByText("70%", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Moderate (40% CV)")).toBeVisible();
    await expect.element(page.getByText("288 readings")).toBeVisible();
  });

  it("Last 24h summary shows LOW and HIGH, and that its figures are estimates, for readings past the sensor's range", async () => {
    await page.viewport(1440, 900);
    await render(DailySummaryWidget);
    const analytics = stats.lastDay!.analytics!;
    statistics.resolve({
      ...stats,
      lastDay: {
        ...stats.lastDay,
        analytics: {
          ...analytics,
          basicStats: {
            ...analytics.basicStats,
            minOutsideSensorRange: SensorRangeSide.Below,
            maxOutsideSensorRange: SensorRangeSide.Above,
          },
          timeInRange: {
            ...analytics.timeInRange,
            outsideSensorRange: { belowPercent: 1, abovePercent: 4 },
          },
        },
      },
    });

    await expect.element(page.getByText("↓ LOW", { exact: true })).toBeVisible();
    await expect.element(page.getByText("↑ HIGH", { exact: true })).toBeVisible();
    await expect
      .element(page.getByTestId("sensor-range-note"))
      .toMatchTextContent("LOW for 1.0% and HIGH for 4.0% of the time");
  });

  it.each([
    [GlycemicVariabilityStatus.Stable, 30, "Stable (30% CV)"],
    [GlycemicVariabilityStatus.Moderate, 40, "Moderate (40% CV)"],
    [GlycemicVariabilityStatus.Variable, 55, "Variable (55% CV)"],
  ])("Last 24h summary renders the served %s variability status", async (status, cv, text) => {
    await page.viewport(1440, 900);
    await render(DailySummaryWidget);
    statistics.resolve({
      lastDay: {
        ...stats.lastDay,
        analytics: {
          ...stats.lastDay.analytics,
          glycemicVariability: { coefficientOfVariation: cv, coefficientOfVariationStatus: status },
        },
      },
    });

    await expect.element(page.getByText(text)).toBeVisible();
  });

  it("Last 24h summary shows the served status even when it disagrees with the figure", async () => {
    await page.viewport(1440, 900);
    await render(DailySummaryWidget);
    statistics.resolve({
      lastDay: {
        ...stats.lastDay,
        analytics: {
          ...stats.lastDay.analytics,
          glycemicVariability: {
            coefficientOfVariation: 10,
            coefficientOfVariationStatus: GlycemicVariabilityStatus.Variable,
          },
        },
      },
    });

    await expect.element(page.getByText("Variable (10% CV)")).toBeVisible();
  });

  it("Last 24h summary says so when the last 24 hours hold no readings", async () => {
    await page.viewport(1440, 900);
    await render(DailySummaryWidget);
    statistics.resolve({ lastDay: { entryCount: 0, analytics: { basicStats: { count: 0 } } } });

    await expect.element(page.getByText("No data in the last 24h")).toBeVisible();
  });

  it.each([
    ["Time in range", TirChartWidget, "Could not load the time in range."],
    ["Total daily dose", TddWidget, "Could not load the total daily dose."],
    ["Last 24h summary", DailySummaryWidget, "Could not load the daily summary."],
  ])("%s says what did not load when its statistics failed", async (_name, Widget, message) => {
    statistics.failure = new Error("down");
    await render(Widget);

    await expect
      .element(page.getByRole("status"))
      .toMatchTextContent(`${message} Reload the page to try again.`);
  });

  it.each([
    ["Time in range", TirChartWidget],
    ["Total daily dose", TddWidget],
    ["Last 24h summary", DailySummaryWidget],
  ])("%s reports no failure to a viewer whose access has no statistics", async (_name, Widget) => {
    statistics.failure = { status: 403, body: { message: "Forbidden" } };
    await render(Widget);

    await expect.element(page.getByText("Not available with your access")).toBeVisible();
    expect(page.getByRole("status").elements()).toHaveLength(0);
  });

  describe("for a viewer whose access leaves a part out", () => {
    const REFUSED = "Not available with your access";
    const withheld = (...withheldParts: StatisticsPart[]) => ({
      lastDay: { withheldParts },
      last90Days: { withheldParts },
    });

    it.each([
      ["Time in range", TirChartWidget, StatisticsPart.Glucose],
      ["Total daily dose", TddWidget, StatisticsPart.Treatments],
      ["Last 24h summary", DailySummaryWidget, StatisticsPart.Glucose],
    ])("%s says so, not that there is no data", async (_name, Widget, part) => {
      await render(Widget);
      statistics.resolve(withheld(part));

      await expect.element(page.getByText(REFUSED, { exact: true })).toBeVisible();
      expect(page.getByText(/No (data|insulin)/).elements()).toHaveLength(0);
      expect(page.getByRole("status").elements()).toHaveLength(0);
    });

    it.each([
      ["Time in range", TirChartWidget, StatisticsPart.Treatments, "in range"],
      ["Total daily dose", TddWidget, StatisticsPart.Glucose, "40.0"],
    ])(
      "%s shows its figures when only another part is left out",
      async (_n, Widget, part, text) => {
        await render(Widget);
        statistics.resolve({ lastDay: { ...stats.lastDay, withheldParts: [part] } });

        await expect.element(page.getByText(text, { exact: true })).toBeVisible();
        expect(page.getByText(REFUSED).elements()).toHaveLength(0);
      }
    );
  });

  it("Total daily dose shows its figures when there are too few readings for a glucose figure", async () => {
    await render(TddWidget);
    statistics.resolve({
      lastDay: { ...stats.lastDay, hasSufficientData: false, analytics: undefined },
    });

    await expect.element(page.getByText("40.0", { exact: true })).toBeVisible();
  });

  it("Total daily dose says that there is no data when nothing was recorded", async () => {
    await render(TddWidget);
    statistics.resolve({ lastDay: { hasSufficientData: true, treatmentCount: 0 } });

    await expect.element(page.getByText("No data in the last 24h")).toBeVisible();
  });

  it("Time in range shows 0% when there are readings and none is in range", async () => {
    await render(TirChartWidget);
    statistics.resolve({
      lastDay: {
        entryCount: 288,
        analytics: {
          timeInRange: { percentages: { veryLow: 0, low: 0, target: 0, high: 20, veryHigh: 80 } },
        },
      },
    });

    await expect.element(page.getByText("in range", { exact: true })).toBeVisible();
    expect(page.getByText("No data available").elements()).toHaveLength(0);
  });

  it.each([
    ["Time in range", TirChartWidget, "No data available"],
    ["Total daily dose", TddWidget, "No data in the last 24h"],
    ["Last 24h summary", DailySummaryWidget, "No data in the last 24h"],
  ])(
    "%s shows its empty state, not an error, when the statistics hold nothing",
    async (_name, Widget, empty) => {
      await render(Widget);
      statistics.resolve({ lastDay: { entryCount: 0 } });

      await expect.element(page.getByText(empty)).toBeVisible();
      expect(page.getByRole("status").elements()).toHaveLength(0);
    }
  );
});
