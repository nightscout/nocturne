import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { paddedAxisMax } from "@nocturne/charts/core";

const start = new Date("2026-09-01T00:00:00Z");
const end = new Date("2026-09-01T06:00:00Z");

let basal: unknown;

vi.mock("#lib/api/actogram.remote.js", () => ({
  getActogramData: () =>
    remoteQuery(() => ({ glucoseData: [], thresholds: {} })),
}));

vi.mock("#lib/api/generated/chartDatas.generated.remote.js", () => ({
  getBasalSeries: () => remoteQuery(() => basal),
}));

import Hypnogram from "./Hypnogram.svelte";

const basalOf = (maxBasalRate: number) => ({
  maxBasalRate,
  points: [
    {
      timestamp: start.getTime(),
      rate: 1,
      scheduledRate: 1,
      origin: "Scheduled",
      fillColor: "insulin-basal",
    },
  ],
});

async function deliveredHeight(maxBasalRate: number): Promise<number> {
  basal = basalOf(maxBasalRate);
  const { container } = render(Hypnogram, {
    stages: [],
    startTime: start,
    endTime: end,
  });
  await expect.element(page.getByText("Basal", { exact: true })).toBeVisible();
  const rect = container.querySelector('rect[opacity="0.6"]');
  return Number(rect?.getAttribute("height"));
}

describe("Hypnogram basal lane", () => {
  beforeEach(() => {
    basal = undefined;
  });

  it.each([2, 4])(
    "draws the delivered rate against the server's maximum, %s U/h, with headroom over it",
    async (maxBasalRate) => {
      const laneDepth = 24;

      expect(await deliveredHeight(maxBasalRate)).toBeCloseTo(
        laneDepth / paddedAxisMax(0, maxBasalRate)!
      );
    }
  );

  it("draws no basal lane for the empty range a reader without treatments.read is sent", async () => {
    basal = basalOf(0);
    render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await new Promise((resolve) => setTimeout(resolve, 200));
    await expect
      .element(page.getByText("Basal", { exact: true }))
      .not.toBeInTheDocument();
  });

  it("draws no basal lane before the server has answered", async () => {
    basal = undefined;
    render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect
      .element(page.getByText("Basal", { exact: true }))
      .not.toBeInTheDocument();
  });
});
