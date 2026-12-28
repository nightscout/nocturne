import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import type { CustomReportRunResponse } from "@nocturne/api-client";
import {
  applyPreferences,
  carbRatioFormat,
  glucoseUnits,
} from "#lib/stores/appearance-store.svelte.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { runCustomReportTemplate } from "#lib/api/generated/customReportTemplateRuns.generated.remote.js";

vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getV4ApiLimits: () => remoteQuery(() => ({ maxDateSpanDays: 366 })),
}));
vi.mock("#lib/api/generated/customReportTemplateRuns.generated.remote.js", () => ({
  runCustomReportTemplate: vi.fn(),
}));

const excludedAsked = vi.hoisted(() => ({
  ranges: [] as { startDate: string; endDate: string }[],
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getExcludedTime: (range: { startDate: string; endDate: string }) => {
    excludedAsked.ranges.push(range);
    return remoteQuery(() => ({ minutes: 90, periods: 1 }));
  },
}));

const setupsAsked = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/generated/aidConfigurations.generated.remote.js", () => ({
  compareAidConfigurations: setupsAsked,
}));

const urlParams = vi.hoisted(() => ({
  preset: "custom",
  aFrom: "2026-09-01",
  aTo: "2026-09-14",
  bFrom: "2026-09-15",
  bTo: "2026-09-28",
  aLabel: "Before",
  bLabel: "After",
  update: (() => {}) as (...args: unknown[]) => void,
}));
vi.mock("runed/kit", () => ({ useSearchParams: () => urlParams }));

import ReportMenuHarness from "#lib/components/reports/ReportMenuHarness.test.svelte";
import ComparisonReport from "./ComparisonReport.svelte";

type Row = {
  metric: string;
  group: string;
  label: string;
  a: number | null;
  b: number | null;
  delta: number | null;
  unit: string;
  direction?: string;
  changePercent?: number | null;
  color?: string;
  basalScheduleMissingHoursA?: number;
  basalScheduleMissingHoursB?: number;
};

const USER = { subjectId: "0193b6a0-0000-7000-8000-0000000000c1", name: "Reader" };
const READER = ["glucose.read", "reports.read"];

let asked: Parameters<typeof runCustomReportTemplate>[0][];
let rows: Row[];
let timeZoneUnavailableReason: string | undefined;

function run(): CustomReportRunResponse {
  const field = (name: string, label: string) => ({ name, label, kind: "text" });
  return {
    spec: { version: 1 },
    errors: [],
    result: {
      spec: { version: 1, title: "Period comparison" },
      units: "mg/dl",
      summary: "",
      warnings: [],
      timeZoneUnavailableReason,
      panels: [
        {
          id: "comparison",
          title: "Two periods side by side",
          kind: "comparison",
          status: "ok",
          window: { from: 0, to: 1 },
          fields: [
            field("metric", "Figure key"),
            field("label", "Figure"),
            field("a", "Before"),
            field("b", "After"),
            field("delta", "Change"),
          ],
          rows,
          summary: "",
        },
      ],
    },
  } as unknown as CustomReportRunResponse;
}

async function cells(label: string) {
  const locator = page.getByText(label, { exact: true });
  await expect.element(locator).toBeVisible();
  return Array.from(locator.element().parentElement!.children).map((cell) =>
    cell.textContent?.trim()
  );
}

beforeEach(() => {
  asked = [];
  timeZoneUnavailableReason = undefined;
  rows = [
    {
      metric: "inRange",
      group: "Time in each range",
      label: "In range",
      a: 60,
      b: 65.5,
      delta: 5.5,
      unit: "%",
      direction: "up",
    },
    {
      metric: "lowMinutesPerDay",
      group: "Overview",
      label: "Time low per day",
      a: 0,
      b: 90,
      delta: 90,
      unit: "min",
      direction: "up",
    },
    {
      metric: "highMinutesPerDay",
      group: "Overview",
      label: "Time high per day",
      a: 60,
      b: 60,
      delta: 0,
      unit: "min",
      direction: "neither",
    },
    {
      metric: "sd",
      group: "Variability and risk",
      label: "Standard deviation",
      a: 40,
      b: 38,
      delta: -2,
      unit: "mg/dL",
      direction: "down",
    },
    {
      metric: "icr",
      group: "Insulin and carbs",
      label: "Carb ratio",
      a: 7.04,
      b: 8,
      delta: 0.96,
      unit: "g/U",
      direction: "up",
    },
  ];
  pageState.data = { user: USER, effectivePermissions: READER };
  applyPreferences({ glucoseUnits: "mg/dl" });
  vi.mocked(runCustomReportTemplate).mockImplementation(((
    input: Parameters<typeof runCustomReportTemplate>[0]
  ) => {
    asked.push(input);
    return remoteQuery(run);
  }) as unknown as typeof runCustomReportTemplate);
});

afterEach(() => {
  carbRatioFormat.current = "1:x";
  glucoseUnits.current = "mg/dl";
});

describe("the comparison page", () => {
  it("says what the figures of each period leave out, over the patient's days", async () => {
    excludedAsked.ranges = [];
    pageState.data = {
      user: USER,
      effectivePermissions: READER,
      reportTimeZone: "Pacific/Kiritimati",
    };
    await render(ComparisonReport, { today: "2026-09-28" });

    const note = page.getByTestId("excluded-time");
    await expect.element(note.getByText("Before: 1h 30m")).toBeVisible();
    await expect.element(note.getByText("After: 1h 30m")).toBeVisible();
    expect(excludedAsked.ranges).toEqual([
      { startDate: "2026-08-31T10:00:00.000Z", endDate: "2026-09-14T10:00:00.000Z" },
      { startDate: "2026-09-14T10:00:00.000Z", endDate: "2026-09-28T10:00:00.000Z" },
    ]);
  });

  it("compares the AAPS setups of the same periods, over the patient's days", async () => {
    const side = { from: 0, to: 1, recorded: true, configurations: [], unknown: [] };
    setupsAsked.mockImplementation(() =>
      remoteQuery(() => ({ a: side, b: side, differences: [] }))
    );
    pageState.data = {
      user: USER,
      effectivePermissions: [...READER, "therapy.read"],
      reportTimeZone: "Pacific/Kiritimati",
    };
    await render(ComparisonReport, { today: "2026-09-28" });

    await expect.element(page.getByText("AAPS setup")).toBeVisible();
    await expect.element(page.getByRole("heading", { name: "Before" })).toBeVisible();
    await expect.element(page.getByRole("heading", { name: "After" })).toBeVisible();
    expect(setupsAsked).toHaveBeenLastCalledWith({
      aFrom: "2026-08-31T10:00:00.000Z",
      aTo: "2026-09-14T10:00:00.000Z",
      bFrom: "2026-09-14T10:00:00.000Z",
      bTo: "2026-09-28T10:00:00.000Z",
    });
  });

  it("runs the comparison template over the periods it shows, with their names, in the viewer's unit", async () => {
    glucoseUnits.current = "mmol";
    await render(ComparisonReport, { today: "2026-09-28" });

    await cells("In range");
    expect(asked.at(-1)).toEqual({
      id: "comparison",
      units: "mmol",
      aFrom: "2026-09-01",
      aTo: "2026-09-14",
      aLabel: "Before",
      bFrom: "2026-09-15",
      bTo: "2026-09-28",
      bLabel: "After",
    });
  });

  it("draws each figure for both periods, with minutes as durations and percentages changing in points", async () => {
    await render(ComparisonReport, { today: "2026-09-28" });

    const low = await cells("Time low per day");
    expect([low[1], low[2], low[4]]).toEqual(["0m", "1h 30m", "+1h 30m"]);
    expect((await cells("Time high per day"))[4]).toBe("±0m");
    const inRange = await cells("In range");
    expect([inRange[1], inRange[2], inRange[4]]).toEqual(["60%", "65.5%", "+5.5 pp"]);
    const sd = await cells("Standard deviation");
    expect([sd[1], sd[2], sd[4]]).toEqual(["40 mg/dL", "38 mg/dL", "−2 mg/dL"]);
  });

  it("writes the carb ratio in the viewer's format", async () => {
    await render(ComparisonReport, { today: "2026-09-28" });
    const ratio = await cells("Carb ratio");
    expect([ratio[1], ratio[2]]).toEqual(["1:7.0", "1:8.0"]);
  });

  it("writes the carb ratio and its change in units per 10 g when the viewer reads it so", async () => {
    carbRatioFormat.current = "U/10g";
    await render(ComparisonReport, { today: "2026-09-28" });
    const ratio = await cells("Carb ratio");
    expect([ratio[1], ratio[2], ratio[4]]).toEqual(["1.42 U/10 g", "1.25 U/10 g", "−0.17 U/10 g"]);
  });

  it("groups the figures under the report's headings", async () => {
    await render(ComparisonReport, { today: "2026-09-28" });
    for (const heading of [
      "Time in each range",
      "Overview",
      "Variability and risk",
      "Insulin and carbs",
    ])
      await expect.element(page.getByRole("heading", { name: heading })).toBeVisible();
  });

  it.each([
    [true, /basal schedule is not shared[\s\S]*30 h/],
    [false, /Basal schedule missing for 30 h/],
  ])(
    "says how much basal a period's insulin leaves out (shared link: %s)",
    async (isShareHost, note) => {
      pageState.data = { user: USER, effectivePermissions: READER, isShareHost };
      rows.push({
        metric: "insulinPerDay",
        group: "Insulin and carbs",
        label: "Total insulin per day",
        a: 20,
        b: 30,
        delta: 10,
        unit: "U",
        basalScheduleMissingHoursA: 30,
        basalScheduleMissingHoursB: 0,
      });
      await render(ComparisonReport, { today: "2026-09-28" });

      const left = page.getByTestId("comparison-basal-note-a");
      await expect.element(left.getByText("Before")).toBeVisible();
      await expect.element(left.getByText(note)).toBeVisible();
      await expect.element(page.getByTestId("comparison-basal-note-b")).not.toBeInTheDocument();
    }
  );

  it("names ADRR in the time zone note when the run has no time zone", async () => {
    timeZoneUnavailableReason = "NotConfigured";
    await render(ComparisonReport, { today: "2026-09-28" });
    await expect
      .element(page.getByText(/average daily risk range \(ADRR\) is not shown/))
      .toBeVisible();
    await expect.element(page.getByText(/do not have a time zone/)).toBeVisible();
  });

  it("shows no time zone note when the run has one", async () => {
    await render(ComparisonReport, { today: "2026-09-28" });
    await cells("In range");
    await expect
      .element(page.getByText(/average daily risk range \(ADRR\) is not shown/))
      .not.toBeInTheDocument();
  });

  it("opens the same periods and names in the builder, from the header's menu", async () => {
    await render(ReportMenuHarness, {
      report: ComparisonReport,
      reportProps: { today: "2026-09-28" },
    });
    await page.getByRole("button", { name: "Report actions" }).click();
    await expect
      .element(page.getByRole("menuitem", { name: "Open as custom report" }))
      .toHaveAttribute(
        "href",
        "/reports/custom/new?template=comparison&aFrom=2026-09-01&aTo=2026-09-14&aLabel=Before&bFrom=2026-09-15&bTo=2026-09-28&bLabel=After"
      );
  });

  it.each([
    {
      reader: "without reports.read",
      data: { user: USER, effectivePermissions: ["glucose.read"] },
    },
    { reader: "on a share or guest link", data: { user: null, effectivePermissions: READER } },
    {
      reader: "limited to 24 hours",
      data: { user: USER, effectivePermissions: READER, limitTo24Hours: true },
    },
  ])("offers no builder to a reader $reader", async ({ data }) => {
    pageState.data = data;
    await render(ReportMenuHarness, {
      report: ComparisonReport,
      reportProps: { today: "2026-09-28" },
    });
    await cells("In range");
    await page.getByRole("button", { name: "Report actions" }).click();
    await expect.element(page.getByRole("menuitem", { name: "Print or save PDF" })).toBeVisible();
    expect(page.getByRole("menuitem", { name: "Open as custom report" }).query()).toBeNull();
  });
});
