import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const analysis = vi.hoisted(() => ({ served: {} as object }));

vi.mock("#lib/api/reports.remote.js", () => ({
  getBasalAnalysisReport: () => remoteQuery(() => analysis.served),
  getHourlyDeliveryReport: () => remoteQuery(() => ({})),
}));

vi.mock("#lib/components/reports/BasalRatePercentileChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));
vi.mock("#lib/components/reports/InsulinDeliveryChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import BasalAnalysisContent from "./BasalAnalysisContent.svelte";

describe("basal analysis content", () => {
  it.each([
    [1, "1 basal event", "1 zero or suspend temp basal was recorded."],
    [2, "2 basal events", "2 zero or suspend temp basals were recorded."],
  ])("counts %i basal events and suspends", async (count, events, suspends) => {
    analysis.served = { stats: { count }, tempBasalInfo: { zeroTemps: count } };
    await render(BasalAnalysisContent, {
      range: { from: "2025-06-01", to: "2025-06-14" },
      dateInfo: { from: new Date(2025, 5, 1), to: new Date(2025, 5, 14), dayCount: 14 },
    });

    await expect.element(page.getByText(events, { exact: true })).toBeVisible();
    await expect.element(page.getByText(suspends)).toBeVisible();
    await expect.element(page.getByText(`Report generated from ${events} between`)).toBeVisible();
  });

  it.each([
    [14, "14 days"],
    [1, "1 day"],
  ])("writes a period of %i as %s", async (dayCount, text) => {
    await render(BasalAnalysisContent, {
      range: { from: "2025-06-01", to: "2025-06-14" },
      dateInfo: {
        from: new Date(2025, 5, 1),
        to: new Date(2025, 5, 14),
        dayCount,
      },
    });

    await expect.element(page.getByText(text, { exact: true })).toBeVisible();
  });
});
