import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const hoisted = vi.hoisted(() => ({
  asked: [] as unknown[],
  charts: {} as Record<number, unknown>,
  served: {} as { startDate: string; endDate: string; reachesToday: boolean },
  /** The range each asked days are read as; `served` for all of them when unset. */
  serve: undefined as ((days: { from: string; to: string }) => object) | undefined,
  days: { fromDay: "2025-06-01", toDay: "2025-06-14" },
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: (input: { from: string; to: string }) => {
    hoisted.asked.push(input);
    return remoteQuery(() => hoisted.serve?.(input) ?? hoisted.served);
  },
}));

vi.mock("#lib/api/chart-data.remote.js", () => ({
  // One query for one window, as the framework caches it, and not asked yet.
  getChartData: ({ endTime }: { endTime: number }) =>
    (hoisted.charts[endTime] ??= remoteQuery(() => `asked to ${endTime}`, {
      ready: () => false,
    })),
}));

vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => hoisted.days,
}));

vi.mock("#lib/components/dashboard/glucose-chart/index.js", async () => ({
  GlucoseChartCard: (await import("#lib/test-stubs/GlucoseChartCard.test-stub.svelte")).default,
}));

import { page as appPage } from "$app/state";
import { openingKey } from "#lib/reports/opening.js";
import ReportPrintHarness, {
  printContexts,
} from "#lib/components/reports/ReportPrintHarness.test.svelte";
import { PRINT_LAYOUT_CLASS } from "#lib/components/charts/print/print-mode.svelte.js";
import ReadingsPage from "./+page.svelte";

describe("readings report", () => {
  beforeEach(() => {
    hoisted.asked = [];
    hoisted.charts = {};
    hoisted.served = {
      startDate: "2025-05-31T23:00:00.000Z",
      endDate: "2025-06-14T22:59:59.999Z",
      reachesToday: false,
    };
  });

  it("asks for the picked days and draws the instants the server read them as", async () => {
    await render(ReadingsPage);

    await expect
      .element(page.getByTestId("glucose-chart"))
      .toHaveAttribute("data-from", "2025-05-31T23:00:00.000Z");
    await expect
      .element(page.getByTestId("glucose-chart"))
      .toHaveAttribute("data-to", "2025-06-14T22:59:59.999Z");
    expect(hoisted.asked).toEqual([{ from: "2025-06-01", to: "2025-06-14" }]);
  });

  it("asks for no forecast over a range the server says ends before today", async () => {
    await render(ReadingsPage);

    await expect
      .element(page.getByTestId("glucose-chart"))
      .toHaveAttribute("data-show-predictions", "false");
  });

  it("asks for a forecast over a range the server says reaches today, whatever its end instant", async () => {
    hoisted.served = { ...hoisted.served, reachesToday: true };
    await render(ReadingsPage);

    await expect
      .element(page.getByTestId("glucose-chart"))
      .toHaveAttribute("data-show-predictions", "true");
    await expect
      .element(page.getByTestId("glucose-chart"))
      .toHaveAttribute("data-to", "2025-06-14T22:59:59.999Z");
  });

  describe("whose document brought the first two windows", () => {
    const hours = (n: number) => ({ startTime: 0, endTime: n * 3_600_000, intervalMinutes: 5 });
    const read = () => page.getByTestId("chart-read");

    beforeEach(() => {
      appPage.data.opening = {
        servedAt: Date.now(),
        answers: {
          [openingKey("getChartData", hours(1))]: Promise.resolve("sent 1"),
          [openingKey("getChartData", hours(2))]: Promise.resolve("sent 2"),
        },
      };
      return () => {
        delete appPage.data.opening;
      };
    });

    it("draws the one it opens on, and asks for a window it comes to later", async () => {
      await render(ReadingsPage);
      await expect.element(read()).toMatchTextContent("sent 1");

      await page.getByRole("button", { name: "Next window" }).click();

      await expect.element(read()).toMatchTextContent("asked");
    });
  });

  describe("on paper", () => {
    const weeks = () => page.getByTestId("printed-week");

    beforeEach(() => {
      hoisted.days = { fromDay: "2025-06-01", toDay: "2025-06-16" };
      hoisted.serve = ({ from, to }) => ({
        startDate: `${from}T00:00:00.000Z`,
        endDate: `${to}T23:59:59.999Z`,
        reachesToday: true,
      });
    });
    afterEach(() => {
      document.documentElement.classList.remove(PRINT_LAYOUT_CLASS);
      hoisted.days = { fromDay: "2025-06-01", toDay: "2025-06-14" };
      hoisted.serve = undefined;
    });

    async function printed() {
      await render(ReportPrintHarness, { report: ReadingsPage });
      await expect.element(page.getByTestId("glucose-chart")).toBeVisible();
      const context = printContexts.at(-1)!;
      context.printing = true;
      hoisted.asked = [];
      await context.prepare();
      expect(weeks().elements()).toHaveLength(0);
      document.documentElement.classList.add(PRINT_LAYOUT_CLASS);
      return context;
    }

    it("prints sideways", async () => {
      await render(ReportPrintHarness, { report: ReadingsPage });
      expect(printContexts.at(-1)!.meta.orientation).toBe("landscape");
    });

    it("gives each seven days a chart of their own, in place of the one on screen", async () => {
      const context = await printed();

      await expect.poll(() => weeks().elements().length).toBe(3);
      expect(hoisted.asked.slice(1)).toEqual([
        { from: "2025-06-01", to: "2025-06-07" },
        { from: "2025-06-08", to: "2025-06-14" },
        { from: "2025-06-15", to: "2025-06-16" },
      ]);
      const charts = page.getByTestId("glucose-chart").elements();
      expect(charts).toHaveLength(4);
      await expect.element(page.getByTestId("glucose-chart").first()).not.toBeVisible();
      expect(new Set(charts.slice(1).map((chart) => chart.getAttribute("data-title"))).size).toBe(
        3
      );
      const expected = [
        ["2025-06-01T00:00:00.000Z", "2025-06-08T00:00:00Z"],
        ["2025-06-08T00:00:00.000Z", "2025-06-15T00:00:00Z"],
        ["2025-06-15T00:00:00.000Z", "2025-06-17T00:00:00Z"],
      ];
      for (const [i, [from, end]] of expected.entries()) {
        const chart = charts[i + 1];
        await expect.element(chart).toBeVisible();
        expect(chart.getAttribute("data-from")).toBe(from);
        expect(chart.getAttribute("data-show-predictions")).toBe("false");
        expect(chart.getAttribute("data-initial")).toContain(`asked to ${Date.parse(end)}`);
      }

      document.documentElement.classList.remove(PRINT_LAYOUT_CLASS);
      context.printing = false;
      await expect.poll(() => weeks().elements().length).toBe(0);
      await expect.element(page.getByTestId("glucose-chart")).toBeVisible();
    });

    it("prints the chart on screen for a period of seven days", async () => {
      hoisted.days = { fromDay: "2025-06-01", toDay: "2025-06-07" };
      await printed();

      await expect.element(page.getByTestId("glucose-chart")).toBeVisible();
      expect(hoisted.asked).toEqual([]);
      expect(weeks().elements()).toHaveLength(0);
    });

    it("keeps the chart on screen for a print that read no weeks, as the browser's own", async () => {
      const context = await printed();
      await expect.poll(() => weeks().elements().length).toBe(3);

      const note = page.getByText("This is the full period on one chart.", { exact: false });
      expect(note.elements()).toHaveLength(0);

      context.printing = false;

      await expect.element(note).toBeVisible();
      await expect.poll(() => weeks().elements().length).toBe(0);
      await expect.element(page.getByTestId("glucose-chart")).toBeVisible();
    });
  });
});
