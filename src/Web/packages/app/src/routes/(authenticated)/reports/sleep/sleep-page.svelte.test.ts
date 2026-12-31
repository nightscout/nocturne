import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { TimeZoneUnavailableReason } from "#lib/api/index.js";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { servedDays } from "#lib/test-stubs/actogram-days.js";
import { contextQuery } from "#lib/test-stubs/remote-resource.js";

const CHATHAM_MINUTES = 13 * 60 + 45;

const hoisted = vi.hoisted(() => ({
  trends: {} as Record<string, unknown>,
  sleepSpans: [] as { startMills: number; endMills: number; state: string }[],
}));

vi.mock("#lib/hooks/actogram-report.svelte.js", () => ({
  useActogramReport: () => ({
    params: {
      dateRangeInput: {},
      dayCount: 1,
    },
    resource: contextQuery(() => ({ sleepSpans: hoisted.sleepSpans, glucoseData: [] })),
    days: servedDays("2026-01-10", 3, CHATHAM_MINUTES).reverse(),
    rangeDayCount: 3,
    sent: { over: (_name: string, query: unknown) => query },
  }),
}));
vi.mock("#lib/api/reports.remote.js", () => ({ getSleepTrends: vi.fn() }));
vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
  contextResource: () => contextQuery(() => hoisted.trends),
}));
vi.mock("runed/kit", () => ({
  useSearchParams: () => ({ source: null }),
}));

import SleepPage from "./+page.svelte";
import { words } from "#lib/test-utils/words.js";

function compositionColumns(container: HTMLElement): SVGRectElement[] {
  const heading = Array.from(container.querySelectorAll("[data-slot='card-title']")).find((el) =>
    el.textContent?.includes("Sleep composition")
  );
  const card = heading?.closest("[data-slot='card']");
  return Array.from(card?.querySelectorAll<SVGRectElement>("rect[fill='transparent']") ?? []);
}

describe("sleep report page", () => {
  beforeEach(() => {
    hoisted.sleepSpans = [];
  });

  it("draws the composition chart over the days the trends report served", async () => {
    hoisted.trends = {
      days: ["2026-01-10", "2026-01-11", "2026-01-12"],
      nights: [
        {
          sessionId: "a",
          displayDate: "2026-01-10",
          deepMinutes: 60,
          remMinutes: 90,
          lightMinutes: 240,
          sleepMinutes: 390,
        },
      ],
      weeks: [],
      summary: { nightCount: 1 },
    };

    const { container } = await render(SleepPage);

    await expect.poll(() => compositionColumns(container).length).toBe(3);
  });

  it("links each actogram row to the night the composition chart shows for that day", async () => {
    const night = (displayDate: string) => ({
      sessionId: displayDate,
      displayDate,
      inBedAt: new Date(`${displayDate}T03:00:00Z`),
      deepMinutes: 60,
      remMinutes: 90,
      lightMinutes: 240,
      sleepMinutes: 390,
    });
    hoisted.trends = {
      days: ["2026-01-10", "2026-01-11", "2026-01-12"],
      nights: [night("2026-01-10"), night("2026-01-12")],
      weeks: [],
      summary: { nightCount: 2 },
    };

    const { container } = await render(SleepPage);

    await expect.poll(() => compositionColumns(container).length).toBe(3);
    const chartLinks = compositionColumns(container).map(
      (column) => column.getAttribute("role") === "link"
    );
    expect(chartLinks).toEqual([true, false, true]);

    const rows = Array.from(
      container.querySelectorAll<HTMLElement>("[data-testid='actogram-row']")
    );
    expect(rows.map((row) => row.dataset.day)).toEqual(["2026-01-12", "2026-01-11", "2026-01-10"]);
    const rowLinked = rows.map((row) => row.querySelector("a") !== null);
    expect(rowLinked).toEqual([...chartLinks].reverse());
  });

  const NOTE = words(
    "Days in range, the weekly breakdown, the composition chart and the actogram rows use UTC days"
  );

  it("says why the days are UTC days when the trends report carries a reason", async () => {
    hoisted.trends = {
      days: ["2026-01-10"],
      nights: [
        {
          sessionId: "a",
          displayDate: "2026-01-10",
          deepMinutes: 60,
          remMinutes: 90,
          lightMinutes: 240,
          sleepMinutes: 390,
        },
      ],
      weeks: [],
      summary: { nightCount: 1 },
      timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
    };

    await render(SleepPage);

    await expect.element(page.getByText(NOTE)).toBeVisible();
    await expect.element(page.getByText(words("do not have a time zone"))).toBeVisible();
  });

  it("shows no note when the trends report carries no reason", async () => {
    hoisted.trends = {
      days: ["2026-01-10"],
      nights: [
        {
          sessionId: "a",
          displayDate: "2026-01-10",
          deepMinutes: 60,
          remMinutes: 90,
          lightMinutes: 240,
          sleepMinutes: 390,
        },
      ],
      weeks: [],
      summary: { nightCount: 1 },
    };

    await render(SleepPage);

    await expect.element(page.getByText("Nights tracked")).toBeVisible();
    await expect.element(page.getByText(NOTE)).not.toBeInTheDocument();
  });

  it("words one night and one low in the singular", async () => {
    hoisted.trends = {
      days: ["2026-01-10"],
      nights: [],
      weeks: [],
      summary: { nightCount: 1, daysInRange: 1, meanTirPct: 90, totalHypoCount: 1 },
    };
    await render(SleepPage);

    await expect.element(page.getByText("night", { exact: true })).toBeVisible();
    await expect.element(page.getByText("low", { exact: true })).toBeVisible();
  });

  it("marks each actogram span with its display lane, not the stage's own text", async () => {
    const day = Date.parse("2026-01-10T00:00:00Z");
    hoisted.sleepSpans = [
      { startMills: day + 3_600_000, endMills: day + 7_200_000, state: "AwakeInBed" },
      { startMills: day + 7_200_000, endMills: day + 10_800_000, state: "Deep" },
    ];
    hoisted.trends = { days: ["2026-01-10"], nights: [], weeks: [], summary: { nightCount: 0 } };

    const { container } = await render(SleepPage);

    await expect
      .poll(() =>
        Array.from(container.querySelectorAll("rect[data-lane]")).map((rect) =>
          rect.getAttribute("data-lane")
        )
      )
      .toContain("awake");
    const lanes = new Set(
      Array.from(container.querySelectorAll("rect[data-lane]")).map((rect) =>
        rect.getAttribute("data-lane")
      )
    );
    expect(lanes).toContain("deep");
    expect(lanes).not.toContain("awakeinbed");
  });

  it("names a stage-less night in the legend as asleep and unstaged", async () => {
    const day = Date.parse("2026-01-10T00:00:00Z");
    hoisted.sleepSpans = [{ startMills: day, endMills: day + 86_400_000, state: "asleep" }];
    hoisted.trends = { days: ["2026-01-10"], nights: [], weeks: [], summary: { nightCount: 0 } };

    await render(SleepPage);

    await expect.element(page.getByText("Asleep (unstaged)", { exact: true })).toBeVisible();
    expect(page.getByText("Unspecified", { exact: true }).elements()).toHaveLength(0);
  });
});
