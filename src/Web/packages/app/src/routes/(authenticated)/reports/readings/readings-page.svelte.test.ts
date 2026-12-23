import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const hoisted = vi.hoisted(() => ({
  asked: [] as unknown[],
  served: {} as { startDate: string; endDate: string; reachesToday: boolean },
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: (input: unknown) => {
    hoisted.asked.push(input);
    return remoteQuery(() => hoisted.served);
  },
}));

vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: () => remoteQuery(() => "asked"),
}));

vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    fromDay: "2025-06-01",
    toDay: "2025-06-14",
  }),
}));

vi.mock("#lib/components/dashboard/glucose-chart/index.js", async () => ({
  GlucoseChartCard: (await import("#lib/test-stubs/GlucoseChartCard.test-stub.svelte")).default,
}));

import { page as appPage } from "$app/state";
import { openingKey } from "#lib/reports/opening.js";
import ReadingsPage from "./+page.svelte";

describe("readings report", () => {
  beforeEach(() => {
    hoisted.asked = [];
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
    const next = () => page.getByRole("button", { name: "Next window" });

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
      render(ReadingsPage);

      await next().click();
      await expect.element(read()).toHaveTextContent("sent 1");
      await next().click();

      await expect.element(read()).toHaveTextContent("asked");
    });

    it("asks for the one it opened on when it comes back to it", async () => {
      render(ReadingsPage);

      await next().click();
      await next().click();
      await page.getByRole("button", { name: "Previous window" }).click();

      await expect.element(read()).toHaveTextContent("asked");
    });
  });
});
