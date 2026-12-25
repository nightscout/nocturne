import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { PRINT_LAYOUT_CLASS } from "#lib/components/charts/print/print-mode.svelte.js";
import { predictionResponse } from "#lib/components/reports/loop-analysis/prediction-accuracy.test-fixtures.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/reports.remote.js", () => ({
  getInsulinDeliveryReport: () => remoteQuery(() => ({ tdd: 40, manualBolusCount: 3 })),
  getDailyBasalBolusReport: () => remoteQuery(() => ({})),
  getHourlyDeliveryReport: () => remoteQuery(() => ({})),
  getBasalAnalysisReport: () => remoteQuery(() => ({ stats: { count: 3 } })),
  getSiteChangeImpactReport: () =>
    remoteQuery(() => ({ siteChangeCount: 4, hasSufficientData: true, summary: {} })),
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    fromDay: "2025-06-01",
    toDay: "2025-06-14",
    startDate: new Date(2025, 5, 1),
    endDate: new Date(2025, 5, 14, 23, 59, 59, 999),
    dayCount: 14,
  }),
}));
vi.mock("#lib/components/reports/BasalBolusRatioChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));
vi.mock("#lib/components/reports/InsulinDeliveryChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));
vi.mock("#lib/components/reports/BasalRatePercentileChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));
vi.mock("#lib/components/reports/SiteChangeImpactChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import PredictionAccuracyBody from "#lib/components/reports/loop-analysis/PredictionAccuracyBody.svelte";
import BasalAnalysisContent from "./basal-analysis/BasalAnalysisContent.svelte";
import InsulinDelivery from "./insulin-delivery/+page.svelte";
import SiteChangeImpact from "./site-change-impact/+page.svelte";

const REPORTS = {
  "insulin delivery": {
    show: () => render(InsulinDelivery),
    explanation: "Understanding basal/bolus balance",
    first: "Avg TDD",
    last: "Clinical reference",
  },
  "basal analysis": {
    show: () =>
      render(BasalAnalysisContent, {
        range: { from: "2025-06-01", to: "2025-06-14" },
        dateInfo: { from: new Date(2025, 5, 1), to: new Date(2025, 5, 14), dayCount: 14 },
      }),
    explanation: "Understanding this report",
    first: "Avg rate",
    last: "Basal insights",
  },
  "site change impact": {
    show: () => render(SiteChangeImpact),
    explanation: "Understanding this report",
    first: "What the averages show",
    last: "What the averages show",
  },
  "prediction accuracy": {
    show: () => render(PredictionAccuracyBody, { props: { response: predictionResponse() } }),
    explanation: "How to read these figures",
    first: "Error by horizon",
    last: "By hour and context",
  },
};

afterEach(() => document.documentElement.classList.remove(PRINT_LAYOUT_CLASS));

describe("a report's explanation", () => {
  it.each(Object.entries(REPORTS))(
    "of %s comes before the figures on screen and after them on paper",
    async (_name, { show, explanation, first, last }) => {
      const text = (name: string) => page.getByText(name, { exact: true });
      const isBefore = (a: string, b: string) =>
        (text(a).element().compareDocumentPosition(text(b).element()) &
          Node.DOCUMENT_POSITION_FOLLOWING) !==
        0;
      await show();

      await expect.element(text(explanation)).toBeVisible();
      await expect.element(text(last)).toBeVisible();
      expect(isBefore(explanation, first)).toBe(true);

      document.documentElement.classList.add(PRINT_LAYOUT_CLASS);

      await expect.poll(() => isBefore(last, explanation)).toBe(true);
      expect(text(explanation).elements()).toHaveLength(1);
    }
  );
});
