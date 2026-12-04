import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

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

  it.each([
    [2, 12],
    [4, 6],
  ])(
    "draws the delivered rate against the server's maximum, %s U/h",
    async (maxBasalRate, height) => {
      expect(await deliveredHeight(maxBasalRate)).toBeCloseTo(height);
    }
  );

  it("draws no basal lane before the server has answered", async () => {
    basal = undefined;
    render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect
      .element(page.getByText("Basal", { exact: true }))
      .not.toBeInTheDocument();
  });
});
