import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, describe, it, expect, vi } from "vitest";
import { page as pageState } from "$app/state";
import { markedBy } from "#lib/test-utils/forced-colors.js";
import type { PunchCardDay } from "#lib/api/index.js";
import CalendarDayCellHarness from "./CalendarDayCellHarness.test.svelte";

vi.mock("#lib/stores/realtime-store.svelte.js", async () => {
  const { tenantThresholds } = await import("#lib/test-stubs/tenant-thresholds.js");
  return { tenantChartThresholds: tenantThresholds() };
});

const noop = () => {};

async function renderCell(
  day: PunchCardDay | { empty: true; dayNumber: number },
  showTirPercent: boolean,
  viewMode: "tir" | "profile" = "tir",
  handleDayClick: (day: PunchCardDay) => void = noop,
  treatmentsWithheld = false,
  opens: "review" | "readings" | undefined = "review"
) {
  return render(CalendarDayCellHarness, {
    day,
    viewMode,
    showTirPercent,
    currentYear: 2025,
    currentMonth: 5,
    trackerEvents: new Map(),
    definitions: [],
    openPopoverId: null,
    units: "mg/dl",
    unitLabel: "mg/dL",
    treatmentsWithheld,
    opens,
    handleDayClick,
    getDefinition: () => undefined,
    getTrackerLevel: () => "none" as const,
    getTrackerTone: () => "text-muted-foreground",
    formatTrackerStartTime: () => null,
    openCompletionDialog: noop,
  });
}

const dayWithData = (inRangePercent: number): PunchCardDay => ({
  date: "2025-06-10",
  timestamp: 1749513600000,
  totalReadings: 288,
  veryLowPercent: 1,
  lowPercent: 4,
  inRangePercent,
  highPercent: 100 - 5 - inRangePercent,
  veryHighPercent: 0,
});

describe("CalendarDayCell TIR percentage", () => {
  it("prints the served in-range percentage, rounded, when shown", async () => {
    const { container } = await renderCell(dayWithData(72.4), true);

    const label = container.querySelector("[data-testid='tir-percent']");
    expect(label?.textContent?.trim()).toBe("72%");
  });

  it("rounds to the nearest whole percent", async () => {
    const { container } = await renderCell(dayWithData(84.6), true);

    expect(container.querySelector("[data-testid='tir-percent']")?.textContent?.trim()).toBe("85%");
  });

  it("prints nothing when the toggle is off", async () => {
    const { container } = await renderCell(dayWithData(72.4), false);

    expect(container.querySelector("[data-testid='tir-percent']")).toBeNull();
  });

  it("prints nothing for a day with no readings", async () => {
    const { container } = await renderCell({ ...dayWithData(0), totalReadings: 0 }, true);

    expect(container.querySelector("[data-testid='tir-percent']")).toBeNull();
  });

  it("prints nothing for a day without data", async () => {
    const { container } = await renderCell({ empty: true, dayNumber: 3 }, true);

    expect(container.querySelector("[data-testid='tir-percent']")).toBeNull();
  });
});

describe("CalendarDayCell profile day domain", () => {
  const hour = 3_600_000;
  const start = 1792879200000;
  const readings = [
    { mills: start, mgdl: 120 },
    { mills: start + 2 * hour, mgdl: 140 },
  ];
  const profileDay = (endTimestamp?: number): PunchCardDay => ({
    ...dayWithData(72),
    date: "2026-10-31",
    timestamp: start,
    endTimestamp,
    entries: readings,
  });

  async function lineRightEdge(day: PunchCardDay) {
    const { container } = await renderCell(day, false, "profile");
    await expect.poll(() => container.querySelector("svg path.lc-area-line")).not.toBeNull();
    const box = (container.querySelector("svg path.lc-area-line") as SVGGraphicsElement).getBBox();
    const plotWidth = container.querySelector("svg")!.getBoundingClientRect().width - 2;
    return { right: box.x + box.width, plotWidth };
  }

  it("spans the sparkline over the day the backend served, from timestamp to endTimestamp", async () => {
    const { right, plotWidth } = await lineRightEdge(profileDay(start + 25 * hour));

    expect(right).toBeCloseTo(plotWidth * (2 / 25), 0);
  });

  it("spans a 23 hour day by its real length", async () => {
    const { right, plotWidth } = await lineRightEdge(profileDay(start + 23 * hour));

    expect(right).toBeCloseTo(plotWidth * (2 / 23), 0);
  });

  it("falls back to the local calendar day of the first reading when endTimestamp is missing", async () => {
    const localMidnight = new Date(2026, 9, 6).getTime();
    const { right, plotWidth } = await lineRightEdge({
      ...profileDay(undefined),
      timestamp: localMidnight,
      entries: [
        { mills: localMidnight, mgdl: 120 },
        { mills: localMidnight + 2 * hour, mgdl: 140 },
      ],
    });

    expect(right).toBeCloseTo(plotWidth * (2 / 24), 0);
  });
});

describe("CalendarDayCell summary", () => {
  it("gives a day with data a text summary of its figures, for a screen reader", async () => {
    const { container } = await renderCell(dayWithData(72.4), false);

    const summary = container.querySelector("[data-testid='chart-summary']");
    expect(summary?.className).toContain("sr-only");
    expect(summary?.textContent).toContain("in range 72.4%");
    expect(summary?.textContent).toContain("low 4.0%");
    expect(summary?.textContent).toContain("mg/dL");
  });

  it("states the day's percentages once in the bar view", async () => {
    const { container } = await renderCell(dayWithData(72.4), false);

    expect(container.querySelectorAll("[data-testid='chart-summary']")).toHaveLength(2);
    expect(container.textContent?.match(/in range/g)).toHaveLength(1);
  });

  it("gives a day without data no summary", async () => {
    const { container } = await renderCell({ empty: true, dayNumber: 3 }, false);

    expect(container.querySelector("[data-testid='chart-summary']")).toBeNull();
  });
});

describe("CalendarDayCell day buttons", () => {
  it.each(["tir", "profile"] as const)(
    "names each %s day button for its own day",
    async (viewMode) => {
      await renderCell(
        { ...dayWithData(72), entries: [{ mills: 1749513600000, mgdl: 120 }] },
        false,
        viewMode
      );
      await renderCell(
        {
          ...dayWithData(60),
          date: "2025-06-11",
          timestamp: 1749600000000,
          entries: [{ mills: 1749600000000, mgdl: 130 }],
        },
        false,
        viewMode
      );

      await expect
        .element(page.getByRole("button", { name: /^Open the report for Tuesday, Jun 10\./ }))
        .toBeInTheDocument();
      await expect
        .element(page.getByRole("button", { name: /^Open the report for Wednesday, Jun 11\./ }))
        .toBeInTheDocument();
      expect(page.getByRole("button", { name: /^Open the report for / }).elements()).toHaveLength(
        2
      );
    }
  );
});

describe("CalendarDayCell coverage", () => {
  it.each(["tir", "profile"] as const)(
    "washes out a %s day the server marks low coverage, and says why",
    async (viewMode) => {
      const { container } = await renderCell(
        { ...dayWithData(72), isLowCoverage: true, coveragePercent: 33.3 },
        false,
        viewMode
      );

      expect(container.querySelector("[data-low-coverage]")).not.toBeNull();
      expect(container.querySelector("[data-testid='chart-summary']")?.textContent).toContain(
        "the readings that statistics use cover 33% of the day"
      );
    }
  );

  it("does not wash out a day with enough data", async () => {
    const { container } = await renderCell(
      { ...dayWithData(72), isLowCoverage: false, coveragePercent: 95 },
      false
    );

    expect(container.querySelector("[data-low-coverage]")).toBeNull();
    expect(container.querySelector("[data-testid='chart-summary']")?.textContent).not.toContain(
      "readings cover"
    );
  });
});

describe("CalendarDayCell coverage figures", () => {
  it("does not round a low day up to the 70% it falls short of", async () => {
    const { container } = await renderCell(
      { ...dayWithData(72), isLowCoverage: true, coveragePercent: 69.6 },
      false
    );

    expect(container.querySelector("[data-testid='chart-summary']")?.textContent).toContain(
      "the readings that statistics use cover 69% of the day"
    );
  });

  it("keeps the in-range figure out of the wash-out", async () => {
    const { container } = await renderCell(
      { ...dayWithData(72), isLowCoverage: true, coveragePercent: 33.3 },
      true
    );

    const washed = container.querySelector("[data-low-coverage]");
    const label = container.querySelector("[data-testid='tir-percent']");
    expect(washed).not.toBeNull();
    expect(label).not.toBeNull();
    expect(washed!.contains(label)).toBe(false);
  });
});

describe("CalendarDayCell without kept readings", () => {
  const emptyDay: PunchCardDay = { date: "2025-06-10", timestamp: 1749513600000, totalReadings: 0 };

  it("says that statistics do not use the day's readings when all are excluded, and opens the day", async () => {
    const opened: string[] = [];
    await renderCell({ ...emptyDay, hasOnlyExcludedReadings: true }, true, "tir", (day) =>
      opened.push(day.date!)
    );

    const cell = page.getByRole("button", {
      name: /10 Not used Statistics do not use the readings of this day\./,
    });
    await expect.element(cell).toBeVisible();
    await cell.click();
    expect(opened).toEqual(["2025-06-10"]);
  });

  it("draws a day with no data as empty", async () => {
    await renderCell({ ...emptyDay, hasOnlyExcludedReadings: false }, true);

    await expect.element(page.getByTestId("excluded-day")).not.toBeInTheDocument();
  });
});

describe("CalendarDayCell today", () => {
  afterEach(() => {
    vi.useRealTimers();
    pageState.data = {};
  });

  it("marks the patient's day, not the viewer's", async () => {
    vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2025, 5, 9, 10, 30) });
    pageState.data = { reportTimeZone: "Pacific/Kiritimati" };
    const { container } = await renderCell(dayWithData(72), true);

    expect(container.querySelector(".border-primary")).not.toBeNull();
  });
});

describe("CalendarDayCell insulin and carbs", () => {
  const figures = {
    ...dayWithData(70),
    totalCarbs: 150,
    totalInsulin: 38.5,
    totalBolus: 20,
    totalBasal: 18.5,
  };

  async function openTooltip(day: PunchCardDay, treatmentsWithheld: boolean) {
    const { container } = await renderCell(day, false, "tir", noop, treatmentsWithheld);
    await userEvent.hover(container.querySelector("button")!);
    await expect.element(page.getByText("Avg glucose:")).toBeVisible();
  }

  it("shows the day's figures", async () => {
    await openTooltip(figures, false);

    await expect.element(page.getByText("150g")).toBeVisible();
    await expect.element(page.getByText("20.0U")).toBeVisible();
    await expect.element(page.getByText("18.5U")).toBeVisible();
    await expect.element(page.getByText(/Not available/)).not.toBeInTheDocument();
  });

  it("says that nothing was recorded on a day with no total, not 0", async () => {
    await openTooltip(dayWithData(70), false);

    await expect
      .element(page.getByText("No insulin and no carbs were recorded on this day."))
      .toBeVisible();
    await expect.element(page.getByText("0.0U")).not.toBeInTheDocument();
  });

  it("says that they are not available when the access leaves them out, not 0", async () => {
    await openTooltip(dayWithData(70), true);

    await expect
      .element(page.getByText("Not available with your access: carbs, bolus, basal"))
      .toBeVisible();
    expect(page.getByText(/^0g$|^0\.0U$|Carbs:|Bolus:|Basal:/).elements()).toHaveLength(0);
  });
});

describe("CalendarDayCell report", () => {
  const entries = [
    { mills: 1749513600000, mgdl: 120 },
    { mills: 1749520800000, mgdl: 140 },
  ];
  const excludedDay = { ...dayWithData(0), totalReadings: 0, hasOnlyExcludedReadings: true };
  const cells = [
    { name: "a bar", day: dayWithData(70), view: "tir", tip: "Avg glucose:" },
    {
      name: "a glucose line",
      day: { ...dayWithData(70), entries },
      view: "profile",
      tip: "Avg glucose:",
    },
    { name: "a day not used", day: excludedDay, view: "tir", tip: "Tuesday, Jun 10" },
  ] as const;

  describe.each(cells)("on $name", ({ day, view, tip }) => {
    const show = async (opens: "review" | "readings" | undefined, onclick = noop as () => void) => {
      // The default would stand in for an undefined argument.
      const { container, rerender } = await renderCell(day, false, view, onclick);
      await rerender({ opens });
      await expect
        .poll(() => container.querySelectorAll("button").length)
        .toBe(opens === undefined ? 0 : 1);
      const target = container.querySelector("[data-tooltip-trigger]");
      await userEvent.hover(target!);
      await expect.element(page.getByText(tip).last()).toBeVisible();
      return container;
    };

    it.each([
      ["review", "Select to view full day report"],
      ["readings", "Select to view the readings of this day"],
    ] as const)("says that a click opens the %s", async (opens, hint) => {
      const onclick = vi.fn();
      const container = await show(opens, onclick);

      await expect.element(page.getByText(/^Select to view/)).toMatchTextContent(hint);
      container.querySelector("button")!.click();
      expect(onclick).toHaveBeenCalledOnce();
    });

    it("is no button when the viewer may open no report", async () => {
      await show(undefined);

      expect(page.getByText(/Select to view|Open the report/).elements()).toHaveLength(0);
    });
  });

  it("marks today, with forced colors", async () => {
    vi.setSystemTime(new Date(2025, 5, 20, 12));
    try {
      const { container, rerender } = await renderCell(dayWithData(70), true);
      const cell = () => container.querySelector(".min-h-20")!;
      const marked = await markedBy(cell(), async () => {
        vi.setSystemTime(new Date(2025, 5, 10, 12));
        await rerender({ day: dayWithData(70) });
      });

      expect(marked).toBeGreaterThan(0.5);
    } finally {
      vi.useRealTimers();
    }
  });
});
