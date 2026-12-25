import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const HOUR = 3_600_000;

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: ({ from, to }: { from: string; to: string }) =>
    remoteQuery(() => ({
      startDate: `${from}T00:00:00.000Z`,
      endDate: `${to}T23:59:59.999Z`,
      reachesToday: false,
    })),
  getReportSubject: () => remoteQuery(() => ({ name: null, dateOfBirth: null })),
}));
vi.mock("#lib/api/chart-data.remote.js", async () => {
  const { transformChartData } = await import("@nocturne/charts/core");
  return {
    getChartData: ({ startTime }: { startTime: number }) =>
      remoteQuery(() =>
        transformChartData({
          maxBasalRate: 2,
          maxIob: 5,
          minIob: 0,
          maxCob: 50,
          thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 },
          glucoseData: Array.from({ length: 48 }, (_, i) => ({
            time: startTime + i * 2 * HOUR,
            sgv: 60 + i * 4,
          })),
          basalSeries: [{ timestamp: startTime, rate: 0.8, scheduledRate: 0.8 }],
          bolusMarkers: [{ time: startTime + 8 * HOUR, insulin: 4 }],
          carbMarkers: [{ time: startTime + 8 * HOUR, carbs: 40 }],
          bgCheckMarkers: [{ time: startTime + 9 * HOUR, glucose: 120 }],
        } as never)
      ),
  };
});
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: () => remoteQuery(() => null),
  getPredictionStatus: () => remoteQuery(() => ({ available: false })),
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ fromDay: "2025-06-01", toDay: "2025-06-16" }),
}));

import { PRINT_LAYOUT_CLASS } from "#lib/components/charts/print/print-mode.svelte.js";
import {
  millimetresToPx,
  PAPER_CONTENT_MM,
  paperContentWidthMm,
} from "#lib/components/reports/print/paper.js";
import ReportPrintHarness, {
  printContexts,
} from "#lib/components/reports/ReportPrintHarness.test.svelte";
import ReadingsWithStore from "./ReadingsWithStore.test.svelte";

const SHEET = {
  width: Math.floor(millimetresToPx(paperContentWidthMm("landscape"))),
  height: Math.floor(millimetresToPx(PAPER_CONTENT_MM)),
};
/** What the reports layout prints above the report when some of the time is excluded. */
const EXCLUDED_TIME_NOTICE_PX = 90;

afterEach(async () => {
  document.documentElement.classList.remove(PRINT_LAYOUT_CLASS);
  await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
});

describe("the printed Readings report", () => {
  it("draws a full-width chart for each week, the first on the sheet of the report's header", async () => {
    await page.viewport(SHEET.width, SHEET.height);
    await render(ReportPrintHarness, {
      report: ReadingsWithStore,
      title: "Day-by-day view",
      period: { from: "2025-06-01", to: "2025-06-16" },
    });
    const context = printContexts.at(-1)!;
    context.printing = true;
    await context.prepare();
    document.documentElement.classList.add(PRINT_LAYOUT_CLASS);
    await cdp().send("Emulation.setEmulatedMedia", { media: "print" });

    const weeks = page.getByTestId("printed-week");
    await expect.poll(() => weeks.elements().length).toBe(3);
    for (const week of weeks.elements()) {
      await vi.waitFor(() => {
        const plot = week.querySelector('[data-testid="glucose-plot"] svg')!;
        expect(plot.getBoundingClientRect().width).toBeGreaterThan(SHEET.width - 60);
        expect(week.querySelectorAll('[data-testid="glucose-plot"] svg circle').length).toBe(
          weeks.elements()[0].querySelectorAll('[data-testid="glucose-plot"] svg circle').length
        );
      });
      expect(week.querySelector('[data-testid="glucose-plot"] svg circle')).not.toBeNull();
    }

    const top = page.getByTestId("printed-report").element().getBoundingClientRect().top;
    const firstEnds = weeks.elements()[0].getBoundingClientRect().bottom - top;
    expect(firstEnds).toBeLessThanOrEqual(SHEET.height - EXCLUDED_TIME_NOTICE_PX);
  });
});
