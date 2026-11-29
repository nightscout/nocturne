import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Component } from "svelte";
import { page as pageState } from "$app/state";
import { GoalComparison, GoalState, GoalUncheckableReason, type GoalsResponse, type GoalView } from "@nocturne/api-client";
import { applyPreferences } from "#lib/stores/appearance-store.svelte.js";
import { createQueryResource, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
import { makeGoal } from "./goal-fixtures.js";

const report = vi.hoisted(() => ({ dayCount: 14 }));

vi.mock("#lib/api/reports.remote.js", () => ({ getReadingCount: vi.fn(), getReportsAnalysis: vi.fn() }));
vi.mock("#lib/api/generated/goals.generated.remote.js", () => ({ getGoals: vi.fn() }));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ dateRangeInput: {} }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  useResourceContext: () => {},
  contextResource: () => ({
    date: { dayCount: report.dayCount, from: new Date("2026-11-16T00:00:00Z"), to: new Date("2026-11-29T23:59:59Z") },
    current: {
      readingCount: 4000,
      averagedStats: [],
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

import ExecutiveSummary from "../../../routes/(authenticated)/reports/executive-summary/+page.svelte";
import Agp from "../../../routes/(authenticated)/reports/agp/+page.svelte";
import ReportPrintHarness, { printContexts } from "./ReportPrintHarness.test.svelte";

const READER = ["glucose.read", "reports.read"];

const answer = (goals: GoalView[]) => remoteQuery<GoalsResponse>(() => ({ goals, canSet: false, canPropose: false }));

/** A caption in the figure strip, the report's first definition list. */
const note = (text: string) => {
  const strip = document.querySelector("dl");
  if (!strip) throw new Error("The report has no figure strip");
  return page.elementLocator(strip).getByText(text, { exact: true });
};

beforeEach(() => {
  report.dayCount = 14;
  pageState.data = { effectivePermissions: READER };
  vi.mocked(getGoals).mockReset();
  vi.mocked(getGoals).mockImplementation((() => answer([])) as unknown as typeof getGoals);
  applyPreferences({ glucoseUnits: "mg/dl", a1cName: "HbA1c", a1cUnits: "percent" });
});

afterEach(async () => {
  pageState.data = {};
  printContexts.length = 0;
  await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
});

function withGoals(...goals: GoalView[]) {
  vi.mocked(getGoals).mockImplementation((() => answer(goals)) as unknown as typeof getGoals);
}

describe.each([
  { name: "executive summary", report: ExecutiveSummary as Component },
  { name: "AGP", report: Agp as Component },
])("the $name figure strip", ({ report: Report }) => {
  it("states the goal in place of the consensus target when the report covers the goal's days", async () => {
    withGoals(makeGoal({ value: 60, days: 14 }));
    render(Report);

    await expect.element(note("Goal: at least 60%, last 14 days")).toBeVisible();
    await expect.element(note("Target: ≥70%")).not.toBeInTheDocument();
    await expect.element(note("Target: <4%")).toBeVisible();
  });

  it("says the report covers other days than the goal, and judges nothing", async () => {
    report.dayCount = 30;
    withGoals(makeGoal({ field: "timeBelow", comparison: GoalComparison.AtMost, value: 3, days: 14 }));
    render(Report);

    await expect.element(note("Goal: at most 3%, last 14 days. This report shows 30 days.")).toBeVisible();
    await expect.element(note("Target: <4%")).not.toBeInTheDocument();
    await expect.element(page.getByText(/Goal (not )?met/)).not.toBeInTheDocument();
  });

  it("keeps every consensus target with no goal", async () => {
    render(Report);

    await expect.element(note("Target: ≥70%")).toBeVisible();
    await expect.element(note("Target: <4%")).toBeVisible();
    await expect.element(note("Target: <25%")).toBeVisible();
    await expect.element(note("Target: ≤36%")).toBeVisible();
    await expect.element(page.getByText(/^Goal:/)).not.toBeInTheDocument();
  });

  it("keeps the consensus target for a goal that is only proposed", async () => {
    withGoals(makeGoal({ state: GoalState.Proposed }));
    render(Report);

    await expect.element(note("Target: ≥70%")).toBeVisible();
    await expect.element(page.getByText(/^Goal:/)).not.toBeInTheDocument();
  });

  it("gives no goal note to a reader who cannot see the figure", async () => {
    withGoals(makeGoal({ uncheckable: GoalUncheckableReason.MissingScope, missingScope: "glucose.read" }));
    render(Report);

    await expect.element(note("Target: ≥70%")).toBeVisible();
    await expect.element(page.getByText(/^Goal:/)).not.toBeInTheDocument();
  });

  it("reads no goals for a reader without reports.read", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"] };
    withGoals(makeGoal());
    render(Report);

    await expect.element(note("Target: ≥70%")).toBeVisible();
    await expect.element(page.getByText(/^Goal:/)).not.toBeInTheDocument();
    expect(getGoals).not.toHaveBeenCalled();
  });

  it("keeps the consensus targets when the goals cannot be read", async () => {
    vi.mocked(getGoals).mockImplementation((() => remoteQueryError(new Error("Forbidden"))) as unknown as typeof getGoals);
    render(Report);

    await expect.element(note("Target: ≥70%")).toBeVisible();
    await expect.element(page.getByText(/^Goal:/)).not.toBeInTheDocument();
  });

  it("converts a glucose goal for a mmol/L reader", async () => {
    applyPreferences({ glucoseUnits: "mmol" });
    withGoals(makeGoal({ field: "mean", comparison: GoalComparison.AtMost, value: 154, unit: "mg/dL" }));
    render(Report);

    await expect.element(note("Goal: at most 8.5 mmol/L, last 14 days")).toBeVisible();
  });

  it("shows the goal note on the printed report", async () => {
    withGoals(makeGoal({ value: 60, days: 14 }));
    render(ReportPrintHarness, { report: Report });
    await printContexts[0].prepare();
    await cdp().send("Emulation.setEmulatedMedia", { media: "print" });

    await expect.element(note("Goal: at least 60%, last 14 days")).toBeVisible();
  });

  it("waits for the goals before it prints", async () => {
    let resolve!: (goals: GoalsResponse) => void;
    const pending = createQueryResource<GoalsResponse>(() => new Promise((r) => (resolve = r)));
    vi.mocked(getGoals).mockImplementation((() => pending) as unknown as typeof getGoals);
    render(ReportPrintHarness, { report: Report });
    await expect.element(note("Target: ≥70%")).toBeVisible();

    let prepared = false;
    const preparing = printContexts[0].prepare().then(() => (prepared = true));
    await new Promise((r) => setTimeout(r, 50));
    expect(prepared).toBe(false);

    resolve({ goals: [makeGoal()], canSet: false, canPropose: false });
    await preparing;
    expect(prepared).toBe(true);
  });
});
