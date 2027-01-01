import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi, type MockInstance } from "vitest";
import { page as pageState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

// The page opens on the current month, so the data is dated in it.
const now = new Date();
const year = now.getFullYear();
const month = now.getMonth();
const date = `${year}-${String(month + 1).padStart(2, "0")}-01`;

const sensorChange = {
  id: "sensor-change-1",
  definitionId: "sensor-change",
  definitionName: "Sensor change",
  startedAt: new Date(year, month, 1, 12).toISOString(),
};

const tracker = vi.hoisted(() => ({ due: false }));
const withheld = vi.hoisted(() => ({ parts: [] as string[] }));
const punchCard = {
  months: [
    {
      year,
      month,
      days: [
        {
          date,
          timestamp: new Date(year, month, 1).getTime(),
          totalReadings: 288,
          inRangePercent: 80,
          lowPercent: 5,
          highPercent: 15,
          entries: [],
        },
      ],
      summary: { dayCount: 1, totalReadings: 288, inRangePercent: 80, avgGlucose: 140 },
    },
  ],
};

const excluded = vi.hoisted(() => ({ asked: [] as { startDate: string; endDate: string }[] }));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getExcludedTime: (range: { startDate: string; endDate: string }) => {
    excluded.asked.push(range);
    return remoteQuery(() => ({ minutes: 90, periods: 1 }));
  },
  getPunchCardData: () => remoteQuery(() => ({ ...punchCard, withheldParts: withheld.parts })),
}));

const history = vi.hoisted(() => ({ refresh: undefined as MockInstance | undefined }));

vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getDefinitions: () => remoteQuery(() => []),
  getActiveInstances: () =>
    remoteQuery(() => [
      tracker.due ? { ...sensorChange, expectedEndAt: sensorChange.startedAt } : sensorChange,
    ]),
  getInstanceHistory: () => {
    const query = remoteQuery(() => []);
    history.refresh = vi.spyOn(query, "refresh");
    return query;
  },
  completeInstance: remoteCommand(() => Promise.resolve()),
}));

const goto = vi.hoisted(() => vi.fn((_url: string, _options?: unknown) => Promise.resolve()));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

vi.mock("@nocturne/coach", () => ({ coachmark: () => () => {} }));

// The app layout supplies the tooltip provider the day cells need.
import CalendarPage from "./CalendarPageHarness.test.svelte";
import Harness from "#lib/stores/RealtimePageHarness.test.svelte";
import { flushSync } from "svelte";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";

describe("calendar page", () => {
  it("says what the figures of the patient's month leave out", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"], reportTimeZone: "UTC" };
    try {
      await render(CalendarPage, {});

      await expect.element(page.getByTestId("excluded-time")).toBeVisible();
      const today = new Date();
      const first = (months: number) =>
        new Date(Date.UTC(today.getUTCFullYear(), today.getUTCMonth() + months, 1)).toISOString();
      expect(excluded.asked).toEqual([{ startDate: first(0), endDate: first(1) }]);
    } finally {
      pageState.data = {};
    }
  });

  it.each([
    { parts: ["Treatments"], names: "carbs, bolus, basal" },
    { parts: ["Glucose"], names: "Blood glucose" },
    { parts: ["Glucose", "Treatments"], names: "Blood glucose, carbs, bolus, basal" },
  ])("names what the access leaves out: $names", async ({ parts, names }) => {
    withheld.parts = parts;
    try {
      await render(CalendarPage, {});

      await expect
        .element(page.getByText(`Not available with your access: ${names}`, { exact: true }))
        .toBeVisible();
    } finally {
      withheld.parts = [];
    }
  });

  describe("on an address that shallow routing changed", () => {
    beforeEach(() => {
      goto.mockClear();
      pageState.url = new URL("http://localhost/calendar?coach=tour");
      pageState.shallow = {
        params: null,
        route: null,
        url: new URL("http://localhost/calendar?kept=1"),
      };
      return () => {
        pageState.url = new URL("http://localhost");
        pageState.shallow = null;
        tracker.due = false;
      };
    });
    const target = () => new URL(goto.mock.lastCall![0]).searchParams;

    it("changes the month there", async () => {
      await render(CalendarPage, {});
      await expect.element(page.getByText("Avg TIR")).toBeVisible();
      document.querySelector<HTMLElement>("button:has(.lucide-chevron-left)")!.click();

      await expect.poll(() => goto.mock.calls).toHaveLength(1);
      expect([...target().keys()].sort()).toEqual(["kept", "month", "year"]);
    });

    it("loads there again after a tracker completes", async () => {
      tracker.due = true;
      await render(CalendarPage, {});
      await page.getByTitle("Sensor change").last().click();
      await page.getByRole("button", { name: "Complete", exact: true }).click();
      await page.getByRole("dialog").getByRole("button", { name: "Complete", exact: true }).click();

      await expect.poll(() => goto.mock.calls).toHaveLength(1);
      expect([...target().keys()]).toEqual(["kept"]);
    });
  });

  describe.each(["tir", "profile"])("a click on a day in the %s view", (viewMode) => {
    const REVIEW = ["glucose.read", "treatments.read", "devices.read", "reports.read"];
    const readings = `/reports/readings?from=${date}&to=${date}&isDefault=false`;

    afterEach(() => {
      localStorage.removeItem("calendar-view-mode");
      pageState.data = {};
    });

    it.each([
      ["all that Day in review needs", REVIEW, `/reports/day-in-review?date=${date}`],
      ["no treatments", REVIEW.filter((s) => s !== "treatments.read"), readings],
      ["no devices", REVIEW.filter((s) => s !== "devices.read"), readings],
    ])("opens a page that a share of %s can load", async (_what, effectivePermissions, url) => {
      localStorage.setItem("calendar-view-mode", viewMode);
      pageState.data = { isShareHost: true, user: null, effectivePermissions };
      goto.mockClear();
      await render(CalendarPage, {});

      await page.getByRole("button", { name: /^Open the report for/ }).click();

      expect(goto.mock.calls.map(([address]) => address)).toEqual([url]);
    });
  });

  it("shows the month it opens on without a change of month", async () => {
    await render(CalendarPage, {});

    await expect.element(page.getByText("Avg TIR")).toBeVisible();
    await expect.element(page.getByText("80.0%", { exact: true })).toBeVisible();
  });

  it("re-reads the tracker history when a tracker completes", async () => {
    let store!: RealtimeStore;
    await render(Harness, {
      Page: CalendarPage,
      onstore: (s: RealtimeStore) => {
        store = s;
        s.trackerHistoryRevision = 0;
      },
    });
    await expect.element(page.getByText("Avg TIR")).toBeVisible();
    expect(history.refresh).not.toHaveBeenCalled();

    store.trackerHistoryRevision++;
    flushSync();

    await vi.waitFor(() => expect(history.refresh).toHaveBeenCalledOnce());
  });

  it("names the buttons that change the month", async () => {
    const name = (offset: number) =>
      new Intl.DateTimeFormat("en-US", { month: "long" }).format(new Date(year, month + offset, 1));
    const title = (offset: number) =>
      page.getByText(`${name(offset)} ${new Date(year, month + offset, 1).getFullYear()}`, {
        exact: true,
      });
    await render(CalendarPage, {});

    await page.getByRole("button", { name: "Previous month" }).click();
    await expect.element(title(-1)).toBeVisible();
    await page.getByRole("button", { name: "Next month" }).click();
    await expect.element(title(0)).toBeVisible();
  });

  it.each([360, 412])("fits the seven days of a week in %ipx", async (width) => {
    const original = [window.innerWidth, window.innerHeight] as const;
    await page.viewport(width, 800);
    try {
      await render(CalendarPage, {});

      await expect.element(page.getByText("Avg TIR")).toBeVisible();
      const week = page.getByTestId("calendar-week").first();
      await expect.element(week).toBeVisible();
      const cells = [...week.element().children];
      expect(cells).toHaveLength(7);
      const rightEdge = Math.max(...cells.map((cell) => cell.getBoundingClientRect().right));
      expect(rightEdge).toBeLessThanOrEqual(width);
      expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(width);
    } finally {
      await page.viewport(original[0], original[1]);
    }
  });

  describe.each(["tir", "profile"])("sticky header in the %s view", (viewMode) => {
    const original = [window.innerWidth, window.innerHeight] as const;

    async function renderScrollable() {
      localStorage.setItem("calendar-view-mode", viewMode);
      await page.viewport(800, 300);
      await render(CalendarPage, {});
      await expect.element(page.getByText("Avg TIR")).toBeVisible();
      await expect
        .element(page.getByRole("radio", { name: viewMode === "tir" ? "TIR" : "Profile" }))
        .toHaveAttribute("aria-checked", "true");
      const dayNumber = page.getByText("1", { exact: true }).first().element();
      const trackerIcon = page.getByTitle("Sensor change").element();
      const header = page.getByRole("heading", { name: "Calendar" }).element().closest(".sticky");
      if (!header) throw new Error("the calendar header is not sticky");
      return { dayNumber, trackerIcon, header };
    }

    function centre(element: Element) {
      const rect = element.getBoundingClientRect();
      return { x: rect.left + rect.width / 2, y: rect.top + rect.height / 2 };
    }

    function topmostAt(element: Element) {
      const { x, y } = centre(element);
      return document.elementFromPoint(x, y);
    }

    afterEach(async () => {
      localStorage.removeItem("calendar-view-mode");
      await page.viewport(original[0], original[1]);
    });

    it("draws the day number and tracker icon above their sparkline", async () => {
      const { dayNumber, trackerIcon } = await renderScrollable();

      expect(topmostAt(dayNumber)).toBe(dayNumber);
      expect(trackerIcon.contains(topmostAt(trackerIcon))).toBe(true);
    });

    it("draws the header above the day number and tracker icon it scrolls over", async () => {
      const { dayNumber, trackerIcon, header } = await renderScrollable();
      const headerHeight = header.getBoundingClientRect().height;
      expect(document.documentElement.scrollHeight).toBeGreaterThan(window.innerHeight);

      window.scrollTo(0, window.scrollY + centre(dayNumber).y - headerHeight / 2);

      expect(centre(dayNumber).y).toBeLessThan(headerHeight);
      expect(centre(trackerIcon).y).toBeLessThan(headerHeight);
      expect(header.contains(topmostAt(dayNumber))).toBe(true);
      expect(header.contains(topmostAt(trackerIcon))).toBe(true);
    });
  });
});
