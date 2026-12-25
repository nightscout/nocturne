import { beforeEach, describe, expect, it, vi } from "vitest";
import { GlucoseStatus, SensorRangeSide, type V4SummaryResponse } from "@nocturne/api-client";
import type { Display, Settings } from "../lib/settings";

const painted = vi.hoisted(() => ({ fills: [] as string[] }));

vi.mock("@nocturne/ui/glucose-icon", () => ({
  paintGlucoseIcon: (_ctx: unknown, icon: { bgColor: string }) => painted.fills.push(icon.bgColor),
}));
vi.mock("../lib/settings", () => ({
  readTileColours: async () => ({
    high: { fill: "high-fill", ink: "ink" },
    neutral: { fill: "neutral-fill", ink: "ink" },
  }),
}));

import { showReading } from "./toolbar";

const MINUTE = 60_000;
const NOW = Date.UTC(2026, 5, 14, 9, 30, 0);
const display: Display = { units: "mg/dl", colorTheme: null, rangePalette: null };
const settings = { toolbarGlucose: true } as Settings;

const summaryAged = (ageMs: number, staleAfterMills?: number): V4SummaryResponse => ({
  current: { sgv: 200, mills: NOW - ageMs, status: GlucoseStatus.High },
  staleAfterMills,
});

beforeEach(() => {
  painted.fills = [];
  vi.useFakeTimers({ toFake: ["Date"], now: NOW });
  vi.stubGlobal(
    "OffscreenCanvas",
    class {
      getContext = () => ({ getImageData: () => ({}) });
    }
  );
  vi.stubGlobal("chrome", {
    action: { setTitle: async () => {}, setIcon: async () => {}, setBadgeText: async () => {} },
  });
});

describe("the toolbar icon", () => {
  it.each([
    [undefined, "Nocturne: 200 mg/dL, "],
    [SensorRangeSide.Above, "Nocturne: HIGH, "],
    [SensorRangeSide.Below, "Nocturne: LOW, "],
  ])("titles a reading %s the sensor's range", async (outsideSensorRange, title) => {
    const titles: string[] = [];
    chrome.action.setTitle = async (details: { title: string }) => void titles.push(details.title);
    const summary = summaryAged(0);
    await showReading(
      { ...summary, current: { ...summary.current, outsideSensorRange } },
      display,
      settings,
      NOW
    );

    expect(titles).toHaveLength(1);
    expect(titles[0].startsWith(title)).toBe(true);
  });

  it.each([
    [12 * MINUTE, "high-fill"],
    [12 * MINUTE + 1, "neutral-fill"],
  ])("paints a reading %d ms old with %s when the server serves no age", async (age, fill) => {
    await showReading(summaryAged(age), display, settings, NOW);

    expect(new Set(painted.fills)).toEqual(new Set([fill]));
  });

  it.each([
    [20 * MINUTE, "high-fill"],
    [20 * MINUTE + 1, "neutral-fill"],
  ])("follows the served age: %d ms old is %s", async (age, fill) => {
    await showReading(summaryAged(age, 20 * MINUTE), display, settings, NOW);

    expect(new Set(painted.fills)).toEqual(new Set([fill]));
  });
});
