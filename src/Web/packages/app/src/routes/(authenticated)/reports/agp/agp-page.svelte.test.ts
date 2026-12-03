import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import type { GoalsResponse } from "@nocturne/api-client";
import { applyPreferences } from "#lib/stores/appearance-store.svelte.js";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
import { getTemplateRun } from "#lib/api/report-template-run.remote.js";

const RANGE = { days: 14, from: null, to: null };

vi.mock("#lib/api/reports.remote.js", () => ({ getReadingCount: vi.fn(), getReportsAnalysis: vi.fn() }));
vi.mock("#lib/api/generated/goals.generated.remote.js", () => ({ getGoals: vi.fn() }));
vi.mock("#lib/api/report-template-run.remote.js", () => ({ getTemplateRun: vi.fn() }));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ dateRangeInput: { days: 14, from: null, to: null }, fromDay: "2026-11-17", toDay: "2026-11-30" }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  useResourceContext: () => {},
  contextResource: () => ({
    date: { from: new Date(2026, 10, 17), to: new Date(2026, 10, 30, 23, 59, 59, 999), dayCount: 14 },
    current: {
      readingCount: 4000,
      analysis: {
        basicStats: { mean: 154 },
        glycemicVariability: { coefficientOfVariation: 31.6, coefficientOfVariationTarget: 36 },
        timeInRange: {
          thresholds: { veryLow: 54, low: 70, targetBottom: 70, targetTop: 180, high: 180, veryHigh: 250 },
          percentages: { target: 68, low: 3, veryLow: 1, belowRange: 4, high: 22, veryHigh: 6, aboveRange: 28 },
        },
      },
    },
  }),
}));

import Agp from "./+page.svelte";

const USER = { subjectId: "0193b6a0-0000-7000-8000-0000000000c1", name: "Reader" };
const READER = ["glucose.read", "reports.read"];

beforeEach(() => {
  pageState.data = { user: USER, effectivePermissions: READER };
  vi.mocked(getGoals).mockImplementation((() =>
    remoteQuery<GoalsResponse>(() => ({ goals: [], canSet: false, canPropose: false }))) as unknown as typeof getGoals);
  vi.mocked(getTemplateRun).mockImplementation((() => pendingQuery()) as unknown as typeof getTemplateRun);
  applyPreferences({ glucoseUnits: "mg/dl" });
});

afterEach(() => {
  vi.restoreAllMocks();
  pageState.data = {};
});

describe("the AGP page's glucose pattern", () => {
  it("is the agp report's profile, run over the page's range in the viewer's unit", async () => {
    applyPreferences({ glucoseUnits: "mmol" });
    render(Agp);

    await expect.element(page.getByTestId("template-chart")).toHaveAttribute("data-template", "agp");
    expect(getTemplateRun).toHaveBeenCalledWith({ ...RANGE, template: "agp", units: "mmol" });
  });

  it("offers a member who reads reports the same report in the builder, over the page's days", async () => {
    render(Agp);

    await expect.element(page.getByRole("link", { name: "Open as custom report" })).toHaveAttribute(
      "href",
      "/reports/custom/new?template=agp&from=2026-11-17&to=2026-11-30",
    );
  });

  it.each([
    { reader: "without reports.read", data: { user: USER, effectivePermissions: ["glucose.read"] } },
    { reader: "on a share or guest link", data: { user: null, effectivePermissions: READER } },
  ])("offers no builder to a reader $reader", async ({ data }) => {
    pageState.data = data;
    render(Agp);

    await expect.element(page.getByTestId("template-chart")).toBeInTheDocument();
    expect(page.getByRole("link", { name: "Open as custom report" }).query()).toBeNull();
  });

  it("says when the run fails, and the rest of the page stays", async () => {
    vi.mocked(getTemplateRun).mockImplementation((() => remoteQueryError({ status: 500, body: { message: "Failed to run the report" } })) as unknown as typeof getTemplateRun);
    render(Agp);

    await expect.element(page.getByTestId("template-chart").getByRole("alert")).toBeInTheDocument();
    await expect.element(page.getByText("Time in range", { exact: true })).toBeInTheDocument();
  });
});
