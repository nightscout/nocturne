import { afterEach, describe, expect, it, vi } from "vitest";
import { render } from "svelte/server";
import { page } from "$app/state";

const reads = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getMultiPeriodStatistics: reads,
}));

import TddWidget from "./TddWidget.svelte";
import TirChartWidget from "./TirChartWidget.svelte";

const lastDay = {
  entryCount: 288,
  analytics: { timeInRange: { percentages: { target: 70 } } },
  insulinDelivery: { tdd: 41.5, totalBasalPerDay: 20 },
};

describe("the statistics tiles in the server's HTML", () => {
  afterEach(() => {
    page.data = {};
  });

  it("show the statistics the page load had ready", async () => {
    page.data = { statistics: { lastDay } };

    expect((await render(TddWidget)).body).toContain("41.5");
    expect((await render(TirChartWidget)).body).toContain("70%");
  });

  it.each([
    ["still on their way", new Promise(() => {})],
    ["not read", null],
  ])("hold their place for statistics %s", async (_name, statistics) => {
    page.data = { statistics };

    expect((await render(TddWidget)).body).toContain("animate-pulse");
    expect(reads).not.toHaveBeenCalled();
  });
});
