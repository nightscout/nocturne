import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  GoalComparison,
  GoalState,
  GoalUncheckableReason,
  TimeZoneUnavailableReason,
  type GoalsResponse,
  type GoalView,
  type PunchCardResponse,
} from "@nocturne/api-client";
import { applyPreferences } from "#lib/stores/appearance-store.svelte.js";
import {
  contextQuery,
  deferredQuery,
  pendingQuery,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";
import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
import { getRangeAnalytics } from "#lib/api/generated/statistics.generated.remote.js";
import { DiabetesPopulation } from "#lib/api/index.js";
import { getReportDays, getReportSubject } from "#lib/api/reports.remote.js";
import { runCustomReportTemplate } from "#lib/api/generated/customReportTemplateRuns.generated.remote.js";
import { formatCalendarDate } from "#lib/components/calendar/calendar-date.js";
import ReportPrintHarness, {
  printContexts,
} from "#lib/components/reports/ReportPrintHarness.test.svelte";
import ReportMenuHarness from "#lib/components/reports/ReportMenuHarness.test.svelte";
import {
  millimetresToPx,
  PAPER_CONTENT_HEIGHT_MM,
  PAPER_CONTENT_MM,
} from "#lib/components/reports/print/paper.js";
import { bandsPanel } from "#lib/server/report-image/report-image.fixtures.js";
import { formatLocale } from "#lib/utils/formatting.js";

const RANGE = { days: 14, from: null, to: null };

/**
 * Goals that differ from the consensus ones, so a goal on screen can only have come from the API's
 * targets and never from a number written in the page.
 */
const TARGETS = {
  targetTIR: 71,
  maxTBR: 3,
  maxTBRVeryLow: 2,
  maxTAR: 26,
  maxTARVeryHigh: 6,
  targetCV: 35,
  targetLow: 70,
  targetHigh: 180,
  targetMeanGlucose: 150 as number | null,
  targetMeanGlucoseMmol: 8.7 as number | null,
  targetGmi: 6.9 as number | null,
};

const analysis = vi.hoisted(() => ({
  targets: {} as Record<string, unknown>,
  count: 4000,
  read: undefined as (() => unknown) | undefined,
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: vi.fn(),
  getReportSubject: vi.fn(),
  getReportDays: vi.fn(),
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getRangeAnalytics: vi.fn(),
}));
vi.mock("#lib/hooks/report-range-read.js", () => ({
  readOverReportRange: (_input: unknown, read: (window: object) => unknown) =>
    read({ startDate: "2026-11-17T00:00:00.000Z", endDate: "2026-11-30T23:59:59.999Z" }),
}));
vi.mock("#lib/api/generated/goals.generated.remote.js", () => ({
  getGoals: vi.fn(),
}));
vi.mock("#lib/api/generated/customReportTemplateRuns.generated.remote.js", () => ({
  runCustomReportTemplate: vi.fn(),
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({
    dateRangeInput: { days: 14, from: null, to: null },
    fromDay: "2026-11-17",
    toDay: "2026-11-30",
  }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  useResourceContext: () => {},
  contextResource: (read: () => unknown) => {
    analysis.read = read;
    return contextQuery(
      () => ({
        analysis: {
          basicStats: {
            mean: 154,
            get count() {
              return analysis.count;
            },
          },
          gmi: { value: 7.0 },
          dataQuality: { cgmActivePercent: 93.4 },
          glycemicVariability: {
            coefficientOfVariation: 31.6,
            coefficientOfVariationTarget: 36,
          },
          clinicalAssessment: {
            get targets() {
              return analysis.targets;
            },
          },
          timeInRange: {
            /**
             * Edges that are not the consensus ones, with the low and high edges apart from the
             * target's, so each range can only show the edge the statistics count that band by.
             */
            thresholds: {
              veryLow: 55,
              low: 73,
              targetBottom: 72,
              targetTop: 178,
              high: 179,
              veryHigh: 245,
            },
            percentages: {
              target: 68,
              tightTarget: 40,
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
      {
        date: {
          from: new Date(2026, 10, 17),
          to: new Date(2026, 10, 30, 23, 59, 59, 999),
          dayCount: 14,
        },
      }
    );
  },
}));

import Agp from "./+page.svelte";

const USER = {
  subjectId: "0193b6a0-0000-7000-8000-0000000000c1",
  name: "Reader",
};
const READER = ["glucose.read", "reports.read"];
const DAY = 86_400_000;

/** The punch card of the page's 14 days, which run over two months; the second day has no readings. */
function punchCard(): PunchCardResponse {
  const day = (n: number) => {
    const start = Date.UTC(2026, 10, 17 + n);
    const date = new Date(start).toISOString().slice(0, 10);
    const entries =
      n === 1
        ? []
        : [
            { mills: start + 3_600_000, mgdl: 120 },
            { mills: start + 7_200_000, mgdl: 200 },
          ];
    return { date, timestamp: start, endTimestamp: start + DAY, entries };
  };
  return {
    months: [
      {
        year: 2026,
        month: 10,
        days: Array.from({ length: 14 }, (_, n) => day(n)),
      },
    ],
  };
}

beforeEach(() => {
  analysis.targets = { ...TARGETS };
  analysis.count = 4000;
  pageState.data = { user: USER, effectivePermissions: READER };
  vi.mocked(getGoals).mockImplementation((() =>
    remoteQuery<GoalsResponse>(() => ({
      goals: [],
      canSet: false,
      canPropose: false,
    }))) as unknown as typeof getGoals);
  vi.mocked(runCustomReportTemplate).mockImplementation((() =>
    pendingQuery()) as unknown as typeof runCustomReportTemplate);
  vi.mocked(getReportSubject).mockImplementation((() =>
    remoteQuery(() => ({
      name: "Alex Reader",
      dateOfBirth: "2001-03-04",
    }))) as unknown as typeof getReportSubject);
  answerDays(() => remoteQuery(punchCard));
  printContexts.length = 0;
  applyPreferences({ glucoseUnits: "mg/dl" });
});

function answerDays(days: () => unknown) {
  vi.mocked(getReportDays).mockImplementation(days as unknown as typeof getReportDays);
}

afterEach(() => {
  vi.restoreAllMocks();
  pageState.data = {};
});

const bandRow = (key: string) =>
  page
    .getByTestId("agp-band")
    .elements()
    .find((row) => row.getAttribute("data-band") === key)!;

const bandRange = (key: string) =>
  bandRow(key).querySelector('[data-testid="agp-band-range"]')?.textContent?.trim() ?? null;

describe("the AGP page's figures", () => {
  it("are judged against the standard's consensus ranges, whatever the person's target group", async () => {
    await render(Agp);
    analysis.read?.();

    expect(getRangeAnalytics).toHaveBeenCalledWith({
      startDate: "2026-11-17T00:00:00.000Z",
      endDate: "2026-11-30T23:59:59.999Z",
      population: DiabetesPopulation.Type1Adult,
    });
  });
});

describe("the AGP page's layout", () => {
  it("has the five sections of the AGP standard, in its order", async () => {
    await render(Agp);

    await expect
      .element(page.getByRole("heading", { name: "Daily glucose profiles" }))
      .toBeInTheDocument();
    expect(
      page
        .getByTestId("agp-section")
        .elements()
        .map((s) => s.getAttribute("data-section"))
    ).toEqual(["header", "time-in-ranges", "glucose-metrics", "profile", "daily-profiles"]);
  });

  it("heads the report with the person's name, date of birth, the period with its day count and the API's time CGM active", async () => {
    await render(Agp);

    const header = page.getByTestId("agp-section").first();
    await expect.element(header).toMatchTextContent("Alex Reader");
    await expect.element(header).toMatchTextContent(
      formatCalendarDate("2001-03-04", formatLocale(), {
        year: "numeric",
        month: "short",
        day: "numeric",
      })
    );
    await expect.element(header).toMatchTextContent("14 days");
    await expect.element(page.getByTestId("agp-cgm-active")).toMatchTextContent("93.4%");
  });
});

describe("the AGP page's time in ranges", () => {
  it("lists the five bands top to bottom with the combined bands after the pair each adds", async () => {
    await render(Agp);

    await expect.element(page.getByTestId("agp-bands")).toBeInTheDocument();
    expect(
      page
        .getByTestId("agp-band")
        .elements()
        .map((row) => row.getAttribute("data-band"))
    ).toEqual(["veryHigh", "high", "above", "target", "low", "veryLow", "below"]);
  });

  it("shows each band's range in the viewer's unit, its percentage and its goal from the API's targets", async () => {
    await render(Agp);
    await expect.element(page.getByTestId("agp-bands")).toBeInTheDocument();

    const expected: Record<
      string,
      {
        label: string;
        range: string | null;
        value: string;
        goal: string | null;
      }
    > = {
      veryHigh: {
        label: "Very high",
        range: "Above 245 mg/dL",
        value: "6%",
        goal: "Goal: less than 6%",
      },
      high: {
        label: "High",
        range: "Above 178 to 245 mg/dL",
        value: "22%",
        goal: null,
      },
      above: {
        label: "High and very high",
        range: null,
        value: "28%",
        goal: "Goal: less than 26%",
      },
      target: {
        label: "Target",
        range: "72 to 178 mg/dL",
        value: "68%",
        goal: "Goal: 71% or more",
      },
      low: {
        label: "Low",
        range: "55 to below 73 mg/dL",
        value: "3%",
        goal: null,
      },
      veryLow: {
        label: "Very low",
        range: "Below 55 mg/dL",
        value: "1%",
        goal: "Goal: less than 2%",
      },
      below: {
        label: "Low and very low",
        range: null,
        value: "4%",
        goal: "Goal: less than 3%",
      },
    };
    for (const [key, band] of Object.entries(expected)) {
      const row = bandRow(key);
      expect(row.textContent, key).toContain(band.label);
      expect(bandRange(key), key).toBe(band.range);
      expect(row.querySelector('[data-testid="agp-band-value"]')?.textContent, key).toBe(
        band.value
      );
      expect(row.querySelector('[data-testid="agp-band-goal"]')?.textContent ?? null, key).toBe(
        band.goal
      );
    }
    await expect
      .element(page.getByText("Each 1% of time in range is about 15 minutes in a day."))
      .toBeInTheDocument();
  });

  it("writes the band edges in mmol/L, each to one place, for a viewer who reads mmol/L", async () => {
    applyPreferences({ glucoseUnits: "mmol" });
    await render(Agp);
    await expect.element(page.getByTestId("agp-bands")).toBeInTheDocument();

    expect(["veryHigh", "high", "target", "low", "veryLow"].map(bandRange)).toEqual([
      "Above 13.6 mmol/L",
      "Above 9.9 to 13.6 mmol/L",
      "4.0 to 9.9 mmol/L",
      "3.1 to below 4.1 mmol/L",
      "Below 3.1 mmol/L",
    ]);
  });

  it("shows no band percentages for a window without readings", async () => {
    analysis.count = 0;
    await render(Agp);
    await expect.element(page.getByTestId("agp-bands")).toBeInTheDocument();

    expect(
      page
        .getByTestId("agp-band-value")
        .elements()
        .map((value) => value.textContent)
    ).toEqual(["–", "–", "–", "–", "–", "–", "–"]);
  });

  it("draws one bar of the five bands, with no tight range in it", async () => {
    await render(Agp);

    await expect.element(page.getByTestId("agp-bands")).toBeInTheDocument();
    expect(page.getByTestId("tight-range-inset").query()).toBeNull();
  });
});

describe("the AGP page's own goals", () => {
  it("adds the person's goal on time in range under the consensus goal", async () => {
    const goal = {
      state: GoalState.Active,
      dataset: "glucose_statistics",
      field: "timeInRangePercent",
      comparison: GoalComparison.AtLeast,
      value: 60,
      unit: "%",
      days: 14,
    } as GoalView;
    vi.mocked(getGoals).mockImplementation((() =>
      remoteQuery<GoalsResponse>(() => ({
        goals: [goal],
        canSet: false,
        canPropose: false,
      }))) as unknown as typeof getGoals);
    await render(Agp);

    await expect.element(page.getByTestId("agp-bands")).toBeInTheDocument();
    const target = bandRow("target").textContent;
    expect(target).toContain("Goal: 71% or more");
    expect(target).toContain("Goal: at least 60%");
    expect(target).toContain("Each 5% increase gives a clinical benefit.");
    expect(bandRow("above").textContent).not.toContain("Goal: at least");
  });

  it("pins the person's goal under the figure it is on, and nowhere else", async () => {
    const goal = (field: string, value: number, unit: string) =>
      ({
        state: GoalState.Active,
        dataset: "glucose_statistics",
        field,
        comparison: GoalComparison.AtMost,
        value,
        unit,
        days: 14,
        scaleMax: 100,
      }) as GoalView;
    vi.mocked(getGoals).mockImplementation((() =>
      remoteQuery<GoalsResponse>(() => ({
        goals: [goal("timeBelow", 4, "%"), goal("cv", 33, "%")],
        canSet: false,
        canPropose: false,
      }))) as unknown as typeof getGoals);
    await render(Agp);

    const pinsIn = (row: Element) => row.querySelectorAll('[data-testid="goal-pin"]').length;
    await expect.poll(() => pinsIn(bandRow("below"))).toBe(1);
    expect(pinsIn(bandRow("above"))).toBe(0);
    expect(pinsIn(bandRow("target"))).toBe(0);
    expect(document.querySelectorAll('[data-testid="goal-pin"]')).toHaveLength(2);
    expect(
      bandRow("below").querySelector('[data-testid="goal-pin"]')?.getAttribute("data-head")
    ).toBe("dashed");
  });

  const atMost = (field: string, value: number, uncheckable?: GoalUncheckableReason) =>
    ({
      state: GoalState.Active,
      dataset: "glucose_statistics",
      field,
      comparison: GoalComparison.AtMost,
      value,
      unit: "%",
      days: 14,
      scaleMax: 100,
      uncheckable,
    }) as GoalView;

  /** Renders the page and waits for the goals, which a print waits for too. */
  async function renderWithGoals(goals: GoalView[]) {
    vi.mocked(getGoals).mockImplementation((() =>
      remoteQuery<GoalsResponse>(() => ({
        goals,
        canSet: false,
        canPropose: false,
      }))) as unknown as typeof getGoals);
    await render(ReportPrintHarness, { report: Agp });
    await expect.element(page.getByTestId("agp-bands")).toBeInTheDocument();
    await printContexts[0].prepare();
  }

  const pins = () => document.querySelectorAll('[data-testid="goal-pin"]');

  it("pins no goal a reader cannot check", async () => {
    await renderWithGoals([atMost("timeBelow", 4, GoalUncheckableReason.MissingScope)]);

    expect(pins()).toHaveLength(0);
  });

  it("pins the goal once the reader can check it, so the absence above is the goal's", async () => {
    await renderWithGoals([atMost("timeBelow", 4)]);

    expect(pins()).toHaveLength(1);
  });

  it("pins no goal in a window without readings, where the figures show a dash", async () => {
    analysis.count = 0;
    await renderWithGoals([atMost("timeBelow", 4), atMost("timeAbove", 25), atMost("cv", 33)]);

    expect(pins()).toHaveLength(0);
  });

  it("puts the person's goal on each other figure under that figure", async () => {
    const goal = (field: string, value: number, unit: string) =>
      ({
        state: GoalState.Active,
        dataset: "glucose_statistics",
        field,
        comparison: GoalComparison.AtMost,
        value,
        unit,
        days: 14,
      }) as GoalView;
    vi.mocked(getGoals).mockImplementation((() =>
      remoteQuery<GoalsResponse>(() => ({
        goals: [
          goal("timeAbove", 21, "%"),
          goal("timeBelow", 4, "%"),
          goal("mean", 141, "mg/dL"),
          goal("cv", 33, "%"),
        ],
        canSet: false,
        canPropose: false,
      }))) as unknown as typeof getGoals);
    await render(Agp);

    await expect.element(page.getByTestId("agp-bands")).toBeInTheDocument();
    const metric = (label: string) =>
      page.getByText(label, { exact: true }).element().closest("div")!.textContent;
    await expect.poll(() => bandRow("above").textContent).toContain("Goal: at most 21%");
    expect(bandRow("below").textContent).toContain("Goal: at most 4%");
    expect(bandRow("above").textContent).not.toContain("Goal: at most 4%");
    expect(bandRow("below").textContent).not.toContain("Goal: at most 21%");
    expect(bandRow("target").textContent).not.toContain("Goal: at most");
    expect(metric("Average glucose")).toContain("Goal: at most 141 mg/dL");
    expect(metric("Glucose variability (%CV)")).toContain("Goal: at most 33%");
    expect(metric("Glucose management indicator (GMI)")).not.toContain("Goal: at most");
  });
});

describe("the AGP page's glucose metrics", () => {
  it("shows the API's average glucose, GMI and %CV, each with the API's goal", async () => {
    await render(Agp);

    const metrics = page.getByTestId("agp-section").nth(2);
    await expect.element(metrics).toMatchTextContent("Average glucose 154 mg/dL");
    await expect.element(metrics).toMatchTextContent("Goal: less than 150 mg/dL");
    await expect.element(metrics).toMatchTextContent("Glucose management indicator (GMI) 7.0 %");
    await expect.element(metrics).toMatchTextContent("Goal: less than 6.9%");
    await expect.element(metrics).toMatchTextContent("Glucose variability (%CV) 31.6 %");
    await expect.element(metrics).toMatchTextContent("Goal: 35% or less");
  });

  it("writes the average glucose goal as the API serves it in the viewer's unit, 154 mg/dL and 8.6 mmol/L", async () => {
    analysis.targets = {
      ...TARGETS,
      targetMeanGlucose: 154,
      targetMeanGlucoseMmol: 8.6,
    };
    await render(Agp);

    const metrics = page.getByTestId("agp-section").nth(2);
    await expect.element(metrics).toMatchTextContent("Goal: less than 154 mg/dL");
  });

  it("writes the average glucose goal as 8.6 mmol/L, not the 8.5 a conversion of 154 mg/dL gives", async () => {
    applyPreferences({ glucoseUnits: "mmol" });
    analysis.targets = {
      ...TARGETS,
      targetMeanGlucose: 154,
      targetMeanGlucoseMmol: 8.6,
    };
    await render(Agp);

    const metrics = page.getByTestId("agp-section").nth(2);
    await expect.element(metrics).toMatchTextContent("Goal: less than 8.6 mmol/L");
    expect(metrics.element().textContent).not.toContain("Goal: less than 8.5");
  });

  it("writes the goal figures in the viewer's regional number format", async () => {
    applyPreferences({ glucoseUnits: "mmol", regionFormat: "de-DE" });
    analysis.targets = {
      ...TARGETS,
      targetMeanGlucose: 154,
      targetMeanGlucoseMmol: 8.6,
    };
    try {
      await render(Agp);

      const metrics = page.getByTestId("agp-section").nth(2);
      await expect.element(metrics).toMatchTextContent("Goal: less than 8,6 mmol/L");
    } finally {
      applyPreferences({ regionFormat: "" });
    }
  });

  it("shows no goal for average glucose or GMI where the API sets none", async () => {
    analysis.targets = {
      ...TARGETS,
      targetMeanGlucose: null,
      targetMeanGlucoseMmol: null,
      targetGmi: null,
    };
    await render(Agp);

    const metrics = page.getByTestId("agp-section").nth(2);
    await expect.element(metrics).toMatchTextContent("Goal: 35% or less");
    expect(metrics.element().textContent).not.toContain("Goal: less than");
  });

  it("shows no average or GMI for a window without readings", async () => {
    analysis.count = 0;
    await render(Agp);

    const metrics = page.getByTestId("agp-section").nth(2);
    await expect.element(metrics).toMatchTextContent("Average glucose – mg/dL");
    await expect.element(metrics).toMatchTextContent("Glucose management indicator (GMI) –");
  });
});

describe("the AGP page's daily glucose profiles", () => {
  it("draws one chart per day of a 14-day window, in two rows of seven", async () => {
    await render(Agp);

    await expect.poll(() => page.getByTestId("agp-day").elements().length).toBe(14);
    const tops = page
      .getByTestId("agp-day")
      .elements()
      .map((day) => day.getBoundingClientRect().top);
    expect(new Set(tops.slice(0, 7)).size).toBe(1);
    expect(new Set(tops.slice(7)).size).toBe(1);
    expect(tops[7]).toBeGreaterThan(tops[0]);
    expect(getReportDays).toHaveBeenCalledWith(RANGE);
  });

  it("opens each day in the day in review", async () => {
    pageState.data = { user: USER, effectivePermissions: ["*"] };
    await render(Agp);

    await expect.poll(() => page.getByTestId("agp-day-link").elements().length).toBe(14);
    const links = page.getByTestId("agp-day-link").elements();
    expect(links[0].getAttribute("href")).toBe("/reports/day-in-review?date=2026-11-17");
    expect(links[13].getAttribute("href")).toBe("/reports/day-in-review?date=2026-11-30");
  });

  it("opens the readings of a day for a viewer who may not read all of the day in review", async () => {
    await render(Agp);

    await expect
      .element(page.getByTestId("agp-day-link").first())
      .toHaveAttribute("href", "/reports/readings?from=2026-11-17&to=2026-11-17&isDefault=false");
  });

  it("opens a day without readings too", async () => {
    pageState.data = { user: USER, effectivePermissions: ["*"] };
    await render(Agp);

    const second = page.getByTestId("agp-day").nth(1);
    await expect.element(second.getByRole("link")).toMatchTextContent("No data");
    await expect
      .element(second.getByRole("link"))
      .toHaveAttribute("href", "/reports/day-in-review?date=2026-11-18");
  });

  it("shades the consensus range behind each day with readings, and says when a day has none", async () => {
    await render(Agp);

    await expect.poll(() => page.getByTestId("sparkline-range-band").elements().length).toBe(13);
    const second = page.getByTestId("agp-day").nth(1);
    await expect.element(second).toMatchTextContent("No data");
  });

  it("draws every day against the one ceiling of the period, with no therapy state in the store", async () => {
    const DAY_MS = 24 * 3_600_000;
    const start = Date.UTC(2026, 10, 17);
    const dayOf = (n: number, readings: number[]) => ({
      date: `2026-11-${17 + n}`,
      timestamp: start + n * DAY_MS,
      endTimestamp: start + (n + 1) * DAY_MS,
      entries: readings.map((mgdl, i) => ({
        mills: start + n * DAY_MS + (i + 1) * 3_600_000,
        mgdl,
      })),
    });
    answerDays(() =>
      remoteQuery(() => ({
        months: [{ year: 2026, month: 10, days: [dayOf(0, [100, 150]), dayOf(1, [100, 380])] }],
      }))
    );
    await render(Agp);

    await expect.poll(() => page.getByTestId("agp-day").elements().length).toBe(2);
    await expect
      .poll(
        () =>
          page.getByTestId("agp-days").element().querySelectorAll("svg path.lc-area-line").length
      )
      .toBe(2);
    const [first, second] = [
      ...page.getByTestId("agp-days").element().querySelectorAll("svg path.lc-area-line"),
    ].map((line) => (line as SVGGraphicsElement).getBBox().height);

    expect(second / first).toBeCloseTo((380 - 100) / (150 - 100), 1);
  });

  it("says why there are no days when the person has no time zone", async () => {
    answerDays(() =>
      remoteQuery<PunchCardResponse>(() => ({
        months: [],
        timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
      }))
    );
    await render(Agp);

    await expect
      .element(page.getByText("The days cannot be shown.", { exact: false }))
      .toBeInTheDocument();
    expect(page.getByTestId("agp-days").query()).toBeNull();
  });

  it("says when the days cannot be read, and the rest of the page stays", async () => {
    answerDays(() =>
      remoteQueryError({
        status: 500,
        body: { message: "The statistics service is down" },
      })
    );
    await render(Agp);

    const daily = page.getByTestId("agp-section").nth(4);
    await expect
      .element(daily.getByRole("alert"))
      .toMatchTextContent("The statistics service is down");
    expect(page.getByTestId("agp-days").query()).toBeNull();
    await expect.element(page.getByRole("heading", { name: "Time in ranges" })).toBeInTheDocument();
  });

  it("holds a place for the days while they are read", async () => {
    answerDays(() => pendingQuery());
    await render(Agp);

    const daily = page.getByTestId("agp-section").nth(4);
    await expect
      .element(daily.getByRole("heading", { name: "Daily glucose profiles" }))
      .toBeInTheDocument();
    expect(daily.element().querySelector('[data-slot="skeleton"]')).not.toBeNull();
    expect(page.getByTestId("agp-days").query()).toBeNull();
  });

  it.each([
    { first: "goals", last: "days" },
    { first: "days", last: "goals" },
  ] as const)("prints only once the $last are read, after the $first", async ({ first, last }) => {
    const reads = {
      days: deferredQuery<PunchCardResponse>(),
      goals: deferredQuery<GoalsResponse>(),
    };
    const settle = {
      days: () => reads.days.settle(punchCard()),
      goals: () => reads.goals.settle({ goals: [], canSet: false, canPropose: false }),
    };
    answerDays(() => reads.days.query);
    vi.mocked(getGoals).mockImplementation((() => reads.goals.query) as unknown as typeof getGoals);
    await render(ReportPrintHarness, { report: Agp });
    await expect
      .element(page.getByRole("heading", { name: "Daily glucose profiles" }))
      .toBeInTheDocument();

    let prepared = false;
    const preparing = printContexts[0].prepare().then(() => (prepared = true));
    settle[first]();
    await new Promise((r) => setTimeout(r, 50));
    expect(prepared, `the print waits for the ${last}`).toBe(false);

    settle[last]();
    await preparing;
    expect(prepared).toBe(true);
  });
});

describe("the AGP page on paper", () => {
  const px = (mm: number) => Math.floor(millimetresToPx(mm));
  /**
   * What app.css's `@page` margin leaves of the smaller sheet, at 96 px to the inch: the page must
   * fit Letter as well as A4, which is taller.
   */
  const PAPER = {
    width: px(PAPER_CONTENT_MM),
    height: px(PAPER_CONTENT_HEIGHT_MM),
  };
  const targetLayer = {
    ...bandsPanel.tracks[0].layers[0],
    id: "target",
    title: "Consensus target range",
    bindings: { x: "hour", edges: ["targetLow", "targetHigh"] },
    fields: [
      { name: "hour", label: "Hour", kind: "time_of_day", unit: "min" },
      {
        name: "targetLow",
        label: "Consensus target range low",
        kind: "number",
        unit: "mg/dL",
      },
      {
        name: "targetHigh",
        label: "Consensus target range high",
        kind: "number",
        unit: "mg/dL",
      },
    ],
    rows: Array.from({ length: 24 }, (_, h) => ({
      hour: h * 60,
      targetLow: 70,
      targetHigh: 180,
    })),
    spans: [{ label: "Consensus target range", low: "targetLow", high: "targetHigh" }],
  };
  const profilePanel = {
    ...bandsPanel,
    id: "profile",
    tracks: [
      {
        ...bandsPanel.tracks[0],
        layers: [targetLayer, ...bandsPanel.tracks[0].layers],
      },
    ],
  };
  afterEach(async () => {
    await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
  });

  it("prints the pin under a figure with a goal", async () => {
    vi.mocked(getGoals).mockImplementation((() =>
      remoteQuery<GoalsResponse>(() => ({
        goals: [
          {
            state: GoalState.Active,
            dataset: "glucose_statistics",
            field: "timeBelow",
            comparison: GoalComparison.AtMost,
            value: 4,
            unit: "%",
            days: 14,
            scaleMax: 100,
          } as GoalView,
        ],
        canSet: false,
        canPropose: false,
      }))) as unknown as typeof getGoals);
    await cdp().send("Emulation.setEmulatedMedia", { media: "print" });
    await render(ReportPrintHarness, { report: Agp });
    await printContexts[0].prepare();

    await expect.element(page.getByTestId("goal-pin-mark")).toBeVisible();
  });

  it("fits the five sections of a 14-day window on one page of either paper size, under the layout's print header", async () => {
    vi.mocked(runCustomReportTemplate).mockImplementation((() =>
      remoteQuery(() => ({
        result: {
          spec: { version: 1, title: "Ambulatory glucose profile" },
          units: "mg/dl",
          summary: "",
          warnings: [],
          panels: [profilePanel],
        },
        spec: { version: 1 },
        errors: [],
      }))) as unknown as typeof runCustomReportTemplate);
    await page.viewport(PAPER.width, PAPER.height);
    await cdp().send("Emulation.setEmulatedMedia", { media: "print" });
    await render(ReportPrintHarness, {
      report: Agp,
      title: "Glucose profile (AGP)",
      period: { from: "2026-11-17", to: "2026-11-30" },
    });

    await expect.element(page.getByTestId("report-layered-chart")).toBeInTheDocument();
    await expect.poll(() => page.getByTestId("agp-day").elements().length).toBe(14);
    const printed = page.getByTestId("printed-report").element();
    expect(printed.querySelector("header")!.offsetHeight).toBeGreaterThan(0);
    expect(printed.getBoundingClientRect().height).toBeLessThanOrEqual(PAPER.height - 16);
  });
});

describe("the AGP page's glucose pattern", () => {
  it("is the agp report's profile, run over the page's range in the viewer's unit", async () => {
    applyPreferences({ glucoseUnits: "mmol" });
    await render(Agp);

    await expect
      .element(page.getByTestId("template-chart"))
      .toHaveAttribute("data-template", "agp");
    expect(runCustomReportTemplate).toHaveBeenCalledWith({
      id: "agp",
      from: "2026-11-17T00:00:00.000Z",
      to: "2026-11-30T23:59:59.999Z",
      units: "mmol",
    });
  });

  it("offers a member who reads reports the same report in the builder, over the page's days, from the header's menu", async () => {
    await render(ReportMenuHarness, { report: Agp });

    await page.getByRole("button", { name: "Report actions" }).click();

    await expect
      .element(page.getByRole("menuitem", { name: "Open as custom report" }))
      .toHaveAttribute("href", "/reports/custom/new?template=agp&from=2026-11-17&to=2026-11-30");
  });

  it("has no builder link in the page itself", async () => {
    await render(Agp);

    await expect.element(page.getByTestId("template-chart")).toBeInTheDocument();
    expect(page.getByText("Open as custom report").query()).toBeNull();
  });

  it.each([
    {
      reader: "without reports.read",
      data: { user: USER, effectivePermissions: ["glucose.read"] },
    },
    {
      reader: "on a share or guest link",
      data: { user: null, effectivePermissions: READER },
    },
    {
      reader: "limited to 24 hours",
      data: { user: USER, effectivePermissions: READER, limitTo24Hours: true },
    },
  ])("offers no builder to a reader $reader", async ({ data }) => {
    pageState.data = data;
    await render(ReportMenuHarness, { report: Agp });

    await expect.element(page.getByTestId("template-chart")).toBeInTheDocument();
    await page.getByRole("button", { name: "Report actions" }).click();
    await expect.element(page.getByRole("menuitem", { name: "Print or save PDF" })).toBeVisible();
    expect(page.getByRole("menuitem", { name: "Open as custom report" }).query()).toBeNull();
  });

  it("says when the run fails, and the rest of the page stays", async () => {
    vi.mocked(runCustomReportTemplate).mockImplementation((() =>
      remoteQueryError({
        status: 500,
        body: { message: "Failed to run the report" },
      })) as unknown as typeof runCustomReportTemplate);
    await render(Agp);

    await expect.element(page.getByTestId("template-chart").getByRole("alert")).toBeInTheDocument();
    await expect.element(page.getByRole("heading", { name: "Time in ranges" })).toBeInTheDocument();
  });
});
