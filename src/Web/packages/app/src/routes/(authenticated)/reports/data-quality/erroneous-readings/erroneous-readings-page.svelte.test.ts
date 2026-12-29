import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  DataExclusionState,
  ErroneousEpisodeKind,
  type ErroneousReadingEpisode,
  type ErroneousReadingsDay,
  type OpenDataExclusion,
} from "#lib/api/index.js";
import { PRINT_LAYOUT_CLASS } from "#lib/components/charts/print/print-mode.svelte.js";
import { contextQuery, remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const resource = vi.hoisted(() => ({
  answer: null as unknown,
  refresh: vi.fn(),
}));
const toasts = vi.hoisted(() => ({
  shown: [] as { message: string; undo?: () => unknown }[],
}));
const marks = vi.hoisted(() => ({
  create: vi.fn(),
  update: vi.fn(),
  remove: vi.fn(),
  day: vi.fn(),
  endOpen: vi.fn(),
  removeOpen: vi.fn(),
  restore: vi.fn(),
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getErroneousReadingsReport: vi.fn(),
}));
vi.mock("#lib/hooks/date-params.svelte.js", () => ({
  requireDateParamsContext: () => ({ dateRangeInput: {} }),
}));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () => contextQuery(() => resource.answer, { refresh: () => resource.refresh() }),
}));
vi.mock("#lib/api/generated/erroneousReadings.generated.remote.js", () => ({
  getErroneousReadingsDay: (input: unknown) => remoteQuery(() => marks.day(input)),
  createMark: remoteCommand((request) => marks.create(request)),
  updateMark: remoteCommand((input) => marks.update(input)),
  deleteMark: remoteCommand((id) => marks.remove(id)),
  endOpenExclusion: remoteCommand((input) => marks.endOpen(input)),
  deleteOpenExclusion: remoteCommand((id) => marks.removeOpen(id)),
}));
vi.mock("#lib/api/generated/stateSpans.generated.remote.js", () => ({
  restoreStateSpan: remoteCommand((id) => marks.restore(id)),
}));
// The dashboard chart needs the realtime store and the chart-data endpoint; it has its own tests. The stub
// draws the card's key, so a drawn chart shows its "Finger stick" item, and moves the brush as its
// handles would.
vi.mock("#lib/components/reports/ReportGlucoseChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/ReportChartBrush.test-stub.svelte")).default,
}));
vi.mock("svelte-sonner", () => ({
  toast: Object.assign(
    (message: string, options?: { action?: { onClick: () => unknown } }) =>
      toasts.shown.push({ message, undo: options?.action?.onClick }),
    { error: (message: string) => toasts.shown.push({ message }) }
  ),
}));

import ErroneousReadingsPage from "./+page.svelte";

const minute = 60_000;
const monday = Date.UTC(2026, 9, 19, 13, 0);
const thursday = Date.UTC(2026, 9, 22, 8, 0);

const episode = (
  start: number,
  invalid: number,
  low: number,
  high: number
): ErroneousReadingEpisode => ({
  kind: ErroneousEpisodeKind.Readings,
  // The API sends a null id on every episode that is not a mark.
  id: null as unknown as undefined,
  startMills: start,
  endMills: start + (invalid - 1) * 5 * minute,
  source: "xDrip",
  invalidCount: invalid,
  uncertainCount: 0,
  excludedMinutes: invalid * 5,
  minMgdl: low,
  maxMgdl: high,
  sensorStatuses: ["G7:Errors"],
  meterReadings: [{ mills: start + 10 * minute, mgdl: 180 }],
});

const mark = (id: string, start: number, length: number): ErroneousReadingEpisode => ({
  kind: ErroneousEpisodeKind.Marked,
  id,
  startMills: start,
  endMills: start + length * minute,
  source: "erroneous-readings",
  excludedMinutes: length,
});

/** A UTC day, as the API cuts it for a patient with no zone. */
const day = (
  date: string,
  episodes: ErroneousReadingEpisode[],
  isolated: number[] = []
): ErroneousReadingsDay => {
  const from = Date.parse(`${date}T00:00:00Z`);
  return {
    date,
    fromMills: from,
    toMills: from + 24 * 60 * minute,
    episodes,
    isolatedReadingMills: isolated,
    invalidReadings: episodes.reduce((n, e) => n + (e.invalidCount ?? 0), 0) + isolated.length,
  };
};

/** Newest day first, as the API sends them. */
const show = (
  days: ErroneousReadingsDay[],
  readingsIncluded = true,
  openExclusions: OpenDataExclusion[] = [],
  notesIncluded = true
) => {
  const invalid = days.reduce((n, d) => n + (d.invalidReadings ?? 0), 0);
  resource.answer = {
    readingsIncluded,
    notesIncluded,
    days,
    openExclusions,
    summary: {
      episodes: days.reduce((n, d) => n + (d.episodes?.length ?? 0), 0),
      invalidReadings: invalid,
      isolatedReadings: days.reduce((n, d) => n + (d.isolatedReadingMills?.length ?? 0), 0),
      uncertainReadings: 0,
      excludedMinutes: invalid * 5,
    },
  };
};

const canWriteGlucose = (yes: boolean, limitTo24Hours = false) => {
  pageState.data = {
    limitTo24Hours,
    effectivePermissions: yes ? ["glucose.readwrite"] : ["glucose.read"],
  };
};

describe("erroneous readings page", () => {
  beforeEach(() => {
    canWriteGlucose(false);
    resource.refresh.mockClear();
    toasts.shown = [];
    for (const fn of Object.values(marks)) fn.mockReset();
  });

  it("says so when the sensor marked nothing as not reliable", async () => {
    show([]);

    await render(ErroneousReadingsPage);

    await expect.element(page.getByText(/did not mark a reading as not reliable/)).toBeVisible();
  });

  it("shows no reading figures, and says why, to a caller whose access has no glucose", async () => {
    show([], false);

    await render(ErroneousReadingsPage);

    await expect.element(page.getByText(/Trio did not report a sensor problem/)).toBeVisible();
    await expect.element(page.getByText("Episodes", { exact: true })).toBeVisible();
    await expect
      .element(page.getByText("Invalid readings", { exact: true }))
      .not.toBeInTheDocument();
    await expect
      .element(page.getByText("Time not counted", { exact: true }))
      .not.toBeInTheDocument();
  });

  it.each([
    ["with no day to show", []],
    ["with days to show", [day("2026-10-22", [episode(thursday, 8, 200, 260)])]],
  ])("says that the notes are left out when the access has no treatments, %s", async (_, days) => {
    show(days, true, [], false);

    await render(ErroneousReadingsPage);

    await expect
      .element(page.getByText(/does not include these notes,\s+because your access/))
      .toBeVisible();
  });

  it("does not say that notes are left out when they were read", async () => {
    show([]);

    await render(ErroneousReadingsPage);

    await expect.element(page.getByText(/did not mark a reading as not reliable/)).toBeVisible();
    await expect.element(page.getByText(/does not include these notes/)).not.toBeInTheDocument();
  });

  it("shows a day with only single invalid readings, which make no episode", async () => {
    show([day("2026-10-19", [], [monday, monday + 60 * minute, monday + 120 * minute])]);

    await render(ErroneousReadingsPage);

    await expect.element(page.getByText("3 on their own", { exact: true })).toBeVisible();
    await expect.element(page.getByText("3 invalid readings · 3 on their own")).toBeVisible();
    await expect.element(page.getByText("Not counted", { exact: true })).not.toBeInTheDocument();
  });

  it("shows one card per day, newest first, with that day's episodes", async () => {
    show([
      day("2026-10-22", [episode(thursday, 8, 200, 260)]),
      day("2026-10-19", [episode(monday, 17, 45, 88)], [monday + 300 * minute]),
    ]);

    await render(ErroneousReadingsPage);

    const cards = page.getByText(/^(Monday|Thursday)/);
    await expect.element(cards.first()).toMatchTextContent(/Thursday/);
    await expect.element(cards.nth(1)).toMatchTextContent(/Monday/);
    await expect.element(page.getByText("1 episode · 8 invalid readings")).toBeVisible();
    await expect
      .element(page.getByText("1 episode · 18 invalid readings · 1 on its own"))
      .toBeVisible();
    await expect.element(page.getByText("200–260", { exact: true })).toBeVisible();
    await expect.element(page.getByText("45–88", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Finger stick", { exact: true }).first()).toBeVisible();
  });

  it("says in text how many sensor error episodes the day's chart shades", async () => {
    show([
      day("2026-10-22", [
        episode(thursday, 8, 200, 260),
        episode(thursday + 60 * minute, 4, 210, 240),
      ]),
    ]);

    await render(ErroneousReadingsPage);

    await expect
      .element(page.getByTestId("chart-summary"))
      .toMatchTextContent("Glucose chart for the day with 2 shaded sensor error episodes.");
  });

  it("draws one day's chart at a time, the newest first", async () => {
    show([
      day("2026-10-22", [episode(thursday, 8, 200, 260)]),
      day("2026-10-19", [episode(monday, 17, 45, 88)]),
    ]);

    await render(ErroneousReadingsPage);

    const legend = page.getByText("Finger stick", { exact: true });
    const showChart = page.getByRole("button", { name: "Show chart" });
    await expect.element(legend.first()).toBeVisible();
    await expect.element(legend.nth(1)).not.toBeInTheDocument();
    await expect.element(showChart.nth(1)).not.toBeInTheDocument();

    await showChart.click();

    await expect.element(legend.nth(1)).not.toBeInTheDocument();
    await expect.element(showChart).toBeVisible();
    await expect.element(page.getByText(/^Thursday/)).toBeVisible();
  });

  it("draws every day's chart on paper, where there is no 'Show chart'", async () => {
    show([
      day("2026-10-22", [episode(thursday, 8, 200, 260)]),
      day("2026-10-19", [episode(monday, 17, 45, 88)]),
    ]);
    document.documentElement.classList.add(PRINT_LAYOUT_CLASS);
    try {
      await render(ErroneousReadingsPage);

      const legend = page.getByText("Finger stick", { exact: true });
      await expect.element(legend.nth(1)).toBeVisible();
      await expect
        .element(page.getByRole("button", { name: "Show chart" }))
        .not.toBeInTheDocument();
    } finally {
      document.documentElement.classList.remove(PRINT_LAYOUT_CLASS);
    }
  });

  it("shows no marking to a caller without glucose write", async () => {
    show([
      day("2026-10-22", [
        episode(thursday, 8, 200, 260),
        mark("mark-1", thursday + 120 * minute, 30),
      ]),
    ]);

    await render(ErroneousReadingsPage);

    await expect
      .element(page.getByText("Marked as not accurate", { exact: true }).first())
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Mark a period" }))
      .not.toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Remove the mark" }))
      .not.toBeInTheDocument();
    await expect.element(page.getByLabelText("Day to mark")).not.toBeInTheDocument();
  });

  it("marks the day's first episode, which the chart's handles then move", async () => {
    canWriteGlucose(true);
    show([day("2026-10-22", [episode(thursday, 8, 200, 260)])]);

    await render(ErroneousReadingsPage);
    await page.getByRole("button", { name: "Mark a period" }).click();

    await expect.element(page.getByText("Period to mark", { exact: true })).toBeVisible();
    await expect
      .element(page.getByTestId("chart-summary"))
      .toMatchTextContent("1 shaded sensor error episode.");

    await page.getByTestId("brush-two-to-three").click();
    const from = Date.parse("2026-10-22T00:00:00Z");
    await page.getByRole("button", { name: "Mark as not accurate" }).click();

    await vi.waitFor(() =>
      expect(marks.create).toHaveBeenCalledWith({
        startMills: from + 120 * minute,
        endMills: from + 180 * minute,
      })
    );
    await vi.waitFor(() => expect(resource.refresh).toHaveBeenCalled());
    await expect.element(page.getByText("Period to mark", { exact: true })).not.toBeInTheDocument();
  });

  it("changes and removes a person's mark, and names it apart from the episodes", async () => {
    canWriteGlucose(true);
    const start = thursday + 120 * minute;
    show([day("2026-10-22", [episode(thursday, 8, 200, 260), mark("mark-1", start, 30)])]);

    await render(ErroneousReadingsPage);

    await expect
      .element(page.getByText("1 episode · 1 marked period · 8 invalid readings"))
      .toBeVisible();
    await expect
      .element(page.getByTestId("chart-summary"))
      .toMatchTextContent(
        "Glucose chart for the day with 1 shaded sensor error episode. 1 marked period is shaded."
      );
    await expect.element(page.getByText("30 min", { exact: true }).first()).toBeVisible();

    await page.getByRole("button", { name: "Change the marked period" }).click();
    await expect.element(page.getByText("Marked period", { exact: true })).toBeVisible();
    await page.getByRole("button", { name: "Save" }).click();
    await vi.waitFor(() =>
      expect(marks.update).toHaveBeenCalledWith({
        id: "mark-1",
        request: { startMills: start, endMills: start + 30 * minute },
      })
    );

    await page.getByRole("button", { name: "Remove the mark" }).click();
    await vi.waitFor(() => expect(marks.remove).toHaveBeenCalledWith("mark-1"));
    await vi.waitFor(() => expect(resource.refresh).toHaveBeenCalledTimes(2));

    const removed = toasts.shown.find((t) => t.message === "The mark is removed.");
    expect(removed?.undo).toBeDefined();
    await removed!.undo!();
    expect(marks.restore).toHaveBeenCalledWith("mark-1");
    expect(marks.create).not.toHaveBeenCalled();
    expect(resource.refresh).toHaveBeenCalledTimes(3);
  });

  it("lists two marks with the same start, and seeds a new mark past the episode they cover", async () => {
    canWriteGlucose(true);
    show([
      day("2026-10-22", [
        episode(thursday, 8, 200, 260),
        mark("mark-1", thursday, 35),
        mark("mark-2", thursday, 35),
      ]),
    ]);

    await render(ErroneousReadingsPage);

    await expect
      .element(page.getByRole("button", { name: "Remove the mark" }).nth(1))
      .toBeVisible();
    await page.getByRole("button", { name: "Remove the mark" }).nth(1).click();
    await vi.waitFor(() => expect(marks.remove).toHaveBeenCalledWith("mark-2"));

    await page.getByRole("button", { name: "Mark a period" }).click();
    await page.getByRole("button", { name: "Mark as not accurate" }).click();
    await vi.waitFor(() => expect(marks.create).toHaveBeenCalled());
    expect(marks.create.mock.calls[0]![0].startMills).not.toBe(thursday);
  });

  it("does not mark a period that ends after the current time, and says why", async () => {
    canWriteGlucose(true);
    const today = new Date().toISOString().slice(0, 10);
    show([day(today, [])]);

    await render(ErroneousReadingsPage);
    await page.getByRole("button", { name: "Mark a period" }).click();
    await page.getByTestId("brush-to-day-end").click();

    await expect.element(page.getByRole("button", { name: "Mark as not accurate" })).toBeDisabled();
    await expect.element(page.getByText(/must not end after the current time/)).toBeVisible();
  });

  it("shows a mark with no end as open to the end of its day, not as one moment", async () => {
    canWriteGlucose(true);
    show([
      day("2026-10-22", [
        {
          ...mark("mark-1", thursday, 960),
          endMills: null as unknown as undefined,
        },
      ]),
    ]);

    await render(ErroneousReadingsPage);

    await expect.element(page.getByText("· No end")).toBeVisible();
    await expect
      .element(page.getByTestId("chart-summary"))
      .toMatchTextContent("1 marked period is shaded. 1 shaded period has no end.");
    await expect.element(page.getByText(/use the list “Periods with no end”/)).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Change the marked period" }))
      .not.toBeInTheDocument();
  });

  it("does not save a changed mark that ends before a limited caller's 24 hours, and says why", async () => {
    canWriteGlucose(true, true);
    show([day("2026-10-22", [mark("mark-1", thursday, 30)])]);

    await render(ErroneousReadingsPage);
    await page.getByRole("button", { name: "Change the marked period" }).click();

    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
    await expect.element(page.getByText(/You can see the last 24 hours only/)).toBeVisible();
  });

  it("lists the open periods when the report range has none, and restores one it removed", async () => {
    canWriteGlucose(true);
    show([], true, [
      {
        id: "open-1",
        startMills: monday,
        state: DataExclusionState.SensorError,
      },
    ]);

    await render(ErroneousReadingsPage);

    await expect.element(page.getByRole("heading", { name: "Periods with no end" })).toBeVisible();
    await page.getByRole("button", { name: /^Remove the period that started/ }).click();
    await vi.waitFor(() => expect(marks.removeOpen).toHaveBeenCalledWith("open-1"));
    await vi.waitFor(() => expect(resource.refresh).toHaveBeenCalledTimes(1));

    const removed = toasts.shown.find((t) => t.message === "The period is removed.");
    await removed!.undo!();
    expect(marks.restore).toHaveBeenCalledWith("open-1");
    expect(marks.create).not.toHaveBeenCalled();
    expect(resource.refresh).toHaveBeenCalledTimes(2);
  });

  it("shows a picked day the report does not list, so a period on it can be marked", async () => {
    canWriteGlucose(true);
    show([day("2026-10-22", [episode(thursday, 8, 200, 260)])]);
    marks.day.mockReturnValue(day("2026-10-20", []));

    await render(ErroneousReadingsPage);
    await page.getByLabelText("Day to mark").fill("2026-10-20");

    await vi.waitFor(() => expect(marks.day).toHaveBeenCalledWith({ date: "2026-10-20" }));
    await expect.element(page.getByText(/^Tuesday/)).toBeVisible();
  });
});

it("shows the times of the page on the patient's clock, and names it", async () => {
  canWriteGlucose(false);
  pageState.data.reportTimeZone = "Asia/Kathmandu";
  show([day("2026-10-19", [mark("m1", monday, 60)])], true, [
    { id: "open-1", startMills: monday, state: DataExclusionState.UserMarked },
  ]);
  await render(ErroneousReadingsPage, {});

  await expect
    .element(page.getByText("Dates and times are in the Asia/Kathmandu time zone."))
    .toBeVisible();
  await expect.element(page.getByText(/^(18:45|6:45\s?pm)–(19:45|7:45\s?pm)$/i)).toBeVisible();
  await expect.element(page.getByText(/(18:45|6:45\s?pm) · No end$/i)).toBeVisible();
});
