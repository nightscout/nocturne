import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { TimeZoneUnavailableReason } from "#lib/api/index.js";
import { servedDay, servedDays } from "#lib/test-stubs/actogram-days.js";

const CHATHAM_MINUTES = 13 * 60 + 45;
const utcDay = servedDay("2025-01-10");

const hoisted = vi.hoisted(() => ({
  current: {} as Record<string, unknown>,
  days: [] as unknown[],
}));

vi.mock("#lib/hooks/actogram-report.svelte.js", async () => {
  const { contextQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    useActogramReport: () => ({
      resource: contextQuery(() => hoisted.current),
      get days() {
        return hoisted.days;
      },
      rangeDayCount: 1,
    }),
  };
});

import StepsPage from "./+page.svelte";

function respond(timeZoneUnavailableReason?: TimeZoneUnavailableReason) {
  hoisted.days = [utcDay];
  hoisted.current = {
    range: { from: 0, to: 0 },
    stepCounts: [{ mills: utcDay.startMills + 12 * 3_600_000, metric: 4321 }],
    stepDayTotals: { "2025-01-10": 4321 },
    glucoseData: [],
    timeZoneUnavailableReason,
  };
}

function rowOf(date: string): HTMLElement {
  return document.querySelector<HTMLElement>(`[data-testid='actogram-row'][data-day='${date}']`)!;
}

function barsIn(row: HTMLElement, extended: boolean): number[] {
  return Array.from(row.querySelectorAll<SVGRectElement>("[data-testid='step-reading']"))
    .filter((bar) => (bar.dataset.extended === "true") === extended)
    .map((bar) => Number(bar.dataset.steps));
}

function totalOf(row: HTMLElement): number {
  const text = row.querySelector("[data-testid='day-total']")!.textContent!;
  return Number(text.replace(/[^0-9]/g, ""));
}

describe("steps report", () => {
  it("shows no figures while the API serves no step summary", async () => {
    respond();
    await render(StepsPage);

    await expect.element(page.getByText("Period", { exact: true })).toBeVisible();
    expect(page.getByText("--", { exact: true }).elements()).toHaveLength(3);
  });

  it("shows the total and daily average the API served", async () => {
    respond();
    hoisted.current.stepSummary = { totalSteps: 12345, dayCount: 3, dailyAverage: 4115 };
    await render(StepsPage);

    await expect.element(page.getByText("12,345")).toBeVisible();
    await expect.element(page.getByText("4,115")).toBeVisible();
  });

  it("words one step on one day in the singular", async () => {
    respond();
    hoisted.current.stepDayTotals = { "2025-01-10": 1 };
    hoisted.current.stepSummary = { totalSteps: 1, dayCount: 1, dailyAverage: 1 };
    await render(StepsPage);

    await expect.element(page.getByText("day", { exact: true })).toBeVisible();
    await expect.element(page.getByText("step", { exact: true }).first()).toBeVisible();
    await expect.element(page.getByTestId("day-total")).toMatchTextContent(/1\s*step\s*$/);
  });

  it("shows the day total on each row when the time zone resolved", async () => {
    respond();
    await render(StepsPage);

    await expect.element(page.getByTestId("step-reading").first()).toBeInTheDocument();
    await expect.element(page.getByTestId("day-total")).toMatchTextContent(/4,321\s*steps/);
    await expect.element(page.getByText(/use\s+UTC days/)).not.toBeInTheDocument();
  });

  it.each([
    [TimeZoneUnavailableReason.NotConfigured, /do not have a time zone/],
    [TimeZoneUnavailableReason.Unrecognised, /does not recognize the time zone/],
    [TimeZoneUnavailableReason.LookupFailed, /did not load/],
  ])(
    "keeps the bars and row totals and says the days are UTC days for %s",
    async (reason, sentence) => {
      respond(reason);
      await render(StepsPage);

      await expect.element(page.getByText(sentence)).toBeVisible();
      await expect
        .element(page.getByText(/The rows and their step totals use\s+UTC days/))
        .toBeVisible();
      await expect.element(page.getByTestId("step-reading").first()).toBeInTheDocument();
      await expect.element(page.getByText("Total steps", { exact: true })).toBeVisible();
      await expect.element(page.getByTestId("day-total")).toMatchTextContent(/4,321\s*steps/);
    }
  );

  it("marks a day whose steps came as one total, and explains the mark", async () => {
    const [first, second] = servedDays("2025-01-10", 2, CHATHAM_MINUTES);
    hoisted.days = [first, second];
    hoisted.current = {
      range: { from: first.startMills, to: second.endMills - 1 },
      stepCounts: [{ mills: second.startMills + 6 * 3_600_000, metric: 2000 }],
      stepDayTotals: { [first.date]: 9000, [second.date]: 2000 },
      daysWithUntimedSteps: [first.date],
      glucoseData: [],
    };
    await render(StepsPage);

    await expect
      .element(page.getByTestId("untimed-key"))
      .toMatchTextContent(/\*\s*Day total, no times sent/);
    expect(rowOf(first.date).querySelector("[data-testid='day-total']")!.textContent).toMatch(
      /9,000\*\s+steps\s+Day total, no times sent/
    );
    expect(rowOf(second.date).querySelector("[data-testid='untimed-mark']")).toBeNull();
  });

  it("prints no key for a mark on a row that a print leaves out", async () => {
    // The hook serves one row in the range; the older day is scroll-back padding.
    const [padding, inRange] = servedDays("2025-01-10", 2, CHATHAM_MINUTES);
    hoisted.days = [inRange, padding];
    hoisted.current = {
      range: { from: inRange.startMills, to: inRange.endMills - 1 },
      stepCounts: [{ mills: inRange.startMills + 6 * 3_600_000, metric: 2000 }],
      stepDayTotals: { [padding.date]: 9000, [inRange.date]: 2000 },
      daysWithUntimedSteps: [padding.date],
      glucoseData: [],
    };
    await render(StepsPage);
    await expect.element(page.getByTestId("untimed-key")).toBeInTheDocument();

    window.dispatchEvent(new Event("beforeprint"));
    await expect.element(page.getByTestId("untimed-key")).not.toBeInTheDocument();

    window.dispatchEvent(new Event("afterprint"));
    await expect.element(page.getByTestId("untimed-key")).toBeInTheDocument();
  });

  it("has no mark and no key when every day has times", async () => {
    respond();
    await render(StepsPage);

    await expect.element(page.getByTestId("day-total")).toBeInTheDocument();
    await expect.element(page.getByTestId("untimed-mark")).not.toBeInTheDocument();
    await expect.element(page.getByTestId("untimed-key")).not.toBeInTheDocument();
  });

  describe("bar scale", () => {
    const days = servedDays("2025-01-10", 2, CHATHAM_MINUTES);
    const [first, second] = days;

    it("scales the bars to the largest sample inside the served range, not the padded window", async () => {
      hoisted.days = days;
      hoisted.current = {
        range: { from: first.startMills, to: first.endMills - 1 },
        stepCounts: [
          { mills: first.startMills + 6 * 3_600_000, metric: 2000 },
          { mills: second.startMills + 6 * 3_600_000, metric: 8000 },
        ],
        stepDayTotals: { [first.date]: 2000, [second.date]: 8000 },
        glucoseData: [],
      };
      await render(StepsPage);

      await expect.element(page.getByTestId("day-total").first()).toBeInTheDocument();
      const tallestInRange = rowOf(first.date).querySelector(
        "[data-steps='2000'][data-extended='false']"
      )!;
      expect(Number(tallestInRange.getAttribute("y"))).toBe(0);
    });
  });

  describe("with a patient zone far from the browser's", () => {
    const days = servedDays("2025-01-10", 2, CHATHAM_MINUTES);
    const [first, second] = days;
    const samples = [
      { mills: first.startMills - 1, metric: 7 },
      { mills: first.startMills, metric: 100 },
      { mills: first.startMills + 6 * 3_600_000, metric: 200 },
      { mills: first.endMills - 1, metric: 300 },
      { mills: first.endMills, metric: 1000 },
      { mills: second.endMills - 1, metric: 2000 },
    ];

    function respondInChatham() {
      hoisted.days = days;
      hoisted.current = {
        range: { from: 0, to: 0 },
        stepCounts: samples.map((s) => ({ mills: s.mills, metric: s.metric })),
        stepDayTotals: Object.fromEntries(
          days.map((day) => [
            day.date,
            samples
              .filter((s) => s.mills >= day.startMills && s.mills < day.endMills)
              .reduce((sum, s) => sum + s.metric, 0),
          ])
        ),
        glucoseData: [],
      };
    }

    it("makes each row's total equal the bars in that row", async () => {
      respondInChatham();
      await render(StepsPage);

      await expect.element(page.getByTestId("day-total").first()).toBeInTheDocument();
      for (const day of days) {
        const row = rowOf(day.date);
        const sum = barsIn(row, false).reduce((a, b) => a + b, 0);
        expect(totalOf(row)).toBe(sum);
      }
    });

    it("puts the edge samples in the rows the served days put them in", async () => {
      respondInChatham();
      await render(StepsPage);

      await expect.element(page.getByTestId("day-total").first()).toBeInTheDocument();
      expect(barsIn(rowOf(first.date), false)).toEqual([100, 200, 300]);
      expect(barsIn(rowOf(second.date), false)).toEqual([1000, 2000]);
      expect(barsIn(rowOf(first.date), true)).toEqual([1000, 2000]);
    });
  });
});
