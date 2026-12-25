import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Component } from "svelte";
import { page as pageState } from "$app/state";
import {
  FlagFactGlucose,
  GoalComparison,
  GoalState,
  GoalUncheckableReason,
  type GoalsResponse,
  type GoalView,
} from "@nocturne/api-client";
import { applyPreferences } from "#lib/stores/appearance-store.svelte.js";
import { formatMediumDateRange } from "#lib/utils/formatting.js";
import {
  contextQuery,
  deferredQuery,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";
import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
import { makeGoal } from "./goal-fixtures.js";
import { figurePin } from "./goal-note.svelte.js";

/** Midday on 30 Nov 2026, in the browser's time zone. */
const NOW = new Date(2026, 10, 30, 12).getTime();

const DEFAULT_RANGE = {
  from: new Date(2026, 10, 17),
  to: new Date(2026, 10, 30, 23, 59, 59, 999),
  dayCount: 14,
};
const PAST_RANGE = {
  from: new Date(2026, 9, 1),
  to: new Date(2026, 9, 14, 23, 59, 59, 999),
  dayCount: 14,
};
const LONGER_RANGE = {
  from: new Date(2026, 9, 31),
  to: new Date(2026, 10, 30, 23, 59, 59, 999),
  dayCount: 30,
};

const ADULT_TARGETS = { targetTIR: 70, maxTBR: 4, maxTAR: 25 };

const report = vi.hoisted(() => ({
  date: { from: new Date(0), to: new Date(0), dayCount: 14 },
  targets: {} as { targetTIR?: number; maxTBR?: number; maxTAR?: number },
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReadingCount: vi.fn(),
  getReportRange: vi.fn(),
  getReportSubject: vi.fn(),
}));
vi.mock("#lib/api/generated/goals.generated.remote.js", () => ({ getGoals: vi.fn() }));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ dateRangeInput: {} }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  useResourceContext: () => {},
  contextResource: () =>
    contextQuery(
      () => ({
        readingCount: 4000,
        averagedStats: [],
        analysis: {
          basicStats: { mean: 154 },
          glycemicVariability: { coefficientOfVariation: 31.6, coefficientOfVariationTarget: 36 },
          clinicalAssessment: { targets: report.targets },
          timeInRange: {
            thresholds: {
              veryLow: 54,
              low: 70,
              targetBottom: 70,
              targetTop: 180,
              high: 180,
              veryHigh: 250,
            },
            percentages: {
              target: 68,
              low: 3,
              veryLow: 1,
              belowRange: 4,
              high: 22,
              veryHigh: 6,
              aboveRange: 28,
            },
          },
        },
      }),
      { date: report.date }
    ),
}));

import ExecutiveSummary from "../../../routes/(authenticated)/reports/executive-summary/+page.svelte";
import ReportPrintHarness, { printContexts } from "./ReportPrintHarness.test.svelte";

const READER = ["glucose.read", "reports.read"];
const USER = { subjectId: "0193b6a0-0000-7000-8000-0000000000c1", name: "Reader" };

const answer = (goals: GoalView[]) =>
  remoteQuery<GoalsResponse>(() => ({ goals, canSet: false, canPropose: false }));

/** A goals read that stays pending until `settle`. */
function pendingGoals() {
  const { query, settle } = deferredQuery<GoalsResponse>();
  return {
    query,
    settle: (goals: GoalView[]) => settle({ goals, canSet: false, canPropose: false }),
  };
}

/** The captions in the figure strip, the report's first definition list, as they read now. */
const stripNotes = () =>
  [...(document.querySelector("dl")?.querySelectorAll("[data-testid=figure-note]") ?? [])].map(
    (p) => p.textContent?.trim() ?? ""
  );

const showsNote = (text: string) => expect.poll(stripNotes).toContain(text);

const showsNoNote = (pattern: RegExp) =>
  expect.poll(() => stripNotes().filter((text) => pattern.test(text))).toEqual([]);

beforeEach(() => {
  report.date = DEFAULT_RANGE;
  report.targets = ADULT_TARGETS;
  vi.spyOn(Date, "now").mockReturnValue(NOW);
  pageState.data = { user: USER, effectivePermissions: READER };
  vi.mocked(getGoals).mockReset();
  vi.mocked(getGoals).mockImplementation((() => answer([])) as unknown as typeof getGoals);
  applyPreferences({ glucoseUnits: "mg/dl", a1cName: "HbA1c", a1cUnits: "percent" });
});

afterEach(async () => {
  vi.restoreAllMocks();
  pageState.data = {};
  printContexts.length = 0;
  await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
});

function withGoals(...goals: GoalView[]) {
  vi.mocked(getGoals).mockImplementation((() => answer(goals)) as unknown as typeof getGoals);
}

function withPending() {
  const pending = pendingGoals();
  vi.mocked(getGoals).mockImplementation((() => pending.query) as unknown as typeof getGoals);
  return pending;
}

describe.each([{ name: "executive summary", report: ExecutiveSummary as Component }])(
  "the $name figure strip",
  ({ report: Report }) => {
    it("reads the goals' terms only, with no progress", async () => {
      await render(Report);

      await showsNote("Target: ≥70%");
      expect(getGoals).toHaveBeenCalledWith({ progress: false });
    });

    it("states the goal in place of the consensus target over the default range, the goal's window", async () => {
      withGoals(makeGoal({ value: 60, days: 14 }));
      await render(Report);

      await showsNote("Goal: at least 60%, last 14 days");
      await showsNoNote(/^Target: ≥70%$/);
      await showsNote("Target: <4%");
    });

    it("states the report's dates over a past range of the goal's days", async () => {
      report.date = PAST_RANGE;
      withGoals(makeGoal({ value: 60, days: 14 }));
      await render(Report);

      const dates = formatMediumDateRange(PAST_RANGE.from, PAST_RANGE.to);
      await showsNote(`Goal: at least 60%, last 14 days. This report shows ${dates}.`);
    });

    it("states the report's dates over a range of other days, and judges nothing", async () => {
      report.date = LONGER_RANGE;
      withGoals(
        makeGoal({ field: "timeBelow", comparison: GoalComparison.AtMost, value: 3, days: 14 })
      );
      await render(Report);

      const dates = formatMediumDateRange(LONGER_RANGE.from, LONGER_RANGE.to);
      await showsNote(`Goal: at most 3%, last 14 days. This report shows ${dates}.`);
      await showsNoNote(/^Target: <4%$/);
      await expect.element(page.getByText(/Goal (not )?met/)).not.toBeInTheDocument();
    });

    it("pins the goal under its figure, with no judgement of the report's range", async () => {
      withGoals(makeGoal({ value: 60, scaleMax: 100 }));
      await render(Report);

      await showsNote("Goal: at least 60%, last 14 days");
      const pins = page.getByTestId("goal-pin");
      await expect.element(pins).toHaveLength(1);
      await expect.element(pins).toHaveAttribute("data-head", "dashed");
      await expect.element(page.getByTestId("goal-pin-mark")).toBeInTheDocument();
      await expect.element(page.getByTestId("goal-pin-fill")).toBeInTheDocument();
    });

    it("opens the goal on the Goals page from its note and pin", async () => {
      withGoals(makeGoal({ id: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", value: 60, scaleMax: 100 }));
      await render(Report);

      const link = page.getByTestId("figure-goal-link");
      await expect
        .element(link)
        .toHaveAttribute("href", "/goals?goal=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
      await expect.element(link).toMatchTextContent("Goal: at least 60%, last 14 days");
      await expect.element(link.getByTestId("goal-pin")).toBeInTheDocument();
    });

    it("pins no goal under a figure with none in force", async () => {
      await render(Report);

      await showsNote("Target: ≥70%");
      await expect.element(page.getByTestId("goal-pin")).not.toBeInTheDocument();
    });

    it("pins no goal that is only proposed", async () => {
      withGoals(makeGoal({ state: GoalState.Proposed, scaleMax: 100 }));
      await render(Report);

      await showsNote("Target: ≥70%");
      await expect.element(page.getByTestId("goal-pin")).not.toBeInTheDocument();
    });

    it.each([
      {
        reason: GoalUncheckableReason.MissingScope,
        missingScope: "glucose.read",
      },
      { reason: GoalUncheckableReason.HistoryLimited, missingScope: undefined },
    ])("pins no goal the reader cannot check ($reason)", async ({ reason, missingScope }) => {
      withGoals(makeGoal({ uncheckable: reason, missingScope, scaleMax: 100 }));
      await render(Report);

      await showsNote("Target: ≥70%");
      await expect.element(page.getByTestId("goal-pin")).not.toBeInTheDocument();
    });

    it("shows the pin when the report prints", async () => {
      withGoals(makeGoal({ value: 60, scaleMax: 100 }));
      await render(ReportPrintHarness, { report: Report });
      await printContexts[0].prepare();
      await cdp().send("Emulation.setEmulatedMedia", { media: "print" });

      await expect.element(page.getByTestId("goal-pin-mark")).toBeVisible();
    });

    it("keeps every consensus target with no goal", async () => {
      await render(Report);

      await showsNote("Target: ≥70%");
      await showsNote("Target: <4%");
      await showsNote("Target: <25%");
      await showsNote("Target: ≤36%");
      await showsNoNote(/^Goal:/);
    });

    it("states the consensus targets of the person's target group, and none where the group has no goal", async () => {
      report.targets = { targetTIR: 50, maxTBR: 1 };
      await render(Report);

      await showsNote("Target: ≥50%");
      await showsNote("Target: <1%");
      await showsNoNote(/^Target: <25%$/);
      await showsNoNote(/^Target: ≥70%$/);
      await expect
        .element(page.getByText("Target for time below 70 mg/dL is under 1%.", { exact: true }))
        .toBeVisible();
      await expect
        .element(page.getByText("Time spent below 70 mg/dL (target: <1%)", { exact: true }))
        .toBeVisible();
      await expect
        .element(page.getByText("Time spent above 180 mg/dL", { exact: true }))
        .toBeVisible();
    });

    it("keeps the consensus target for a goal that is only proposed", async () => {
      withGoals(makeGoal({ state: GoalState.Proposed }));
      await render(Report);

      await showsNote("Target: ≥70%");
      await showsNoNote(/^Goal:/);
    });

    it.each([
      { reason: GoalUncheckableReason.MissingScope, missingScope: "glucose.read" },
      { reason: GoalUncheckableReason.HistoryLimited, missingScope: undefined },
    ])(
      "gives no goal note to a reader who cannot see the figure ($reason)",
      async ({ reason, missingScope }) => {
        withGoals(makeGoal({ uncheckable: reason, missingScope }));
        await render(Report);

        await showsNote("Target: ≥70%");
        await showsNoNote(/^Goal:/);
      }
    );

    it.each([
      {
        reader: "without reports.read",
        data: { user: USER, effectivePermissions: ["glucose.read"] },
      },
      { reader: "on a share or guest link", data: { user: null, effectivePermissions: READER } },
    ])("reads no goals for a reader $reader", async ({ data }) => {
      pageState.data = data;
      withGoals(makeGoal());
      await render(Report);

      await showsNote("Target: ≥70%");
      await showsNoNote(/^Goal:/);
      expect(getGoals).not.toHaveBeenCalled();
    });

    it("keeps the consensus targets when the goals cannot be read", async () => {
      vi.mocked(getGoals).mockImplementation((() =>
        remoteQueryError(new Error("Forbidden"))) as unknown as typeof getGoals);
      await render(Report);

      await showsNote("Target: ≥70%");
      await showsNoNote(/^Goal:/);
    });

    it("converts a glucose goal for a mmol/L reader", async () => {
      applyPreferences({ glucoseUnits: "mmol" });
      withGoals(
        makeGoal({
          field: "mean",
          comparison: GoalComparison.AtMost,
          value: 154,
          unit: "mg/dL",
          glucose: FlagFactGlucose.Level,
        })
      );
      await render(Report);

      await showsNote("Goal: at most 8.5 mmol/L, last 14 days");
    });

    it("shows no consensus target while the goals are read, then the goal", async () => {
      const pending = withPending();
      await render(Report);

      await expect.element(page.getByText("Time in range", { exact: true }).first()).toBeVisible();
      await showsNoNote(/^Target:/);
      await showsNoNote(/^Goal:/);

      pending.settle([makeGoal({ value: 60 })]);

      await showsNote("Goal: at least 60%, last 14 days");
      await showsNote("Target: <4%");
    });

    it("prints the goal note once the goals are read", async () => {
      const pending = withPending();
      await render(ReportPrintHarness, { report: Report });

      let prepared = false;
      const preparing = printContexts[0].prepare().then(() => (prepared = true));
      await new Promise((r) => setTimeout(r, 50));
      expect(prepared, "the print waits for the goals").toBe(false);

      pending.settle([makeGoal({ value: 60 })]);
      await preparing;
      await cdp().send("Emulation.setEmulatedMedia", { media: "print" });

      await showsNote("Goal: at least 60%, last 14 days");
      const printed = [...document.querySelectorAll("dl [data-testid=figure-note]")].find(
        (p) => p.textContent?.trim() === "Goal: at least 60%, last 14 days"
      );
      await expect.element(page.elementLocator(printed!)).toBeVisible();
    });
  }
);

describe("the pin under a figure", () => {
  const fact = { dataset: "glucose_statistics", field: "timeInRangePercent" };

  it("takes the active goal on the same dataset and field, with the figure as its fill", () => {
    const pin = figurePin([makeGoal()], fact, 55);

    expect(pin?.progress).toEqual({ value: 55 });
  });

  it("takes no goal another dataset holds on the same field", () => {
    expect(figurePin([makeGoal({ dataset: "sensor_detail" })], fact, 55)).toBeUndefined();
  });

  it("takes no goal on another field", () => {
    expect(figurePin([makeGoal({ field: "timeBelow" })], fact, 55)).toBeUndefined();
  });

  it("takes no goal that is not active, that the reader cannot check, or for a report with no figure", () => {
    expect(figurePin([makeGoal({ state: GoalState.Proposed })], fact, 55)).toBeUndefined();
    expect(
      figurePin([makeGoal({ uncheckable: GoalUncheckableReason.MissingScope })], fact, 55)
    ).toBeUndefined();
    expect(figurePin([makeGoal()], fact, undefined)).toBeUndefined();
    expect(figurePin(undefined, fact, 55)).toBeUndefined();
  });
});
