import { remoteCommand, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";

const { getChartData } = vi.hoisted(() => ({ getChartData: vi.fn() }));

vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));
vi.mock("#lib/api/generated/erroneousReadings.generated.remote.js", () => ({
  createMark: remoteCommand(() => undefined),
  updateMark: remoteCommand(() => undefined),
  deleteMark: remoteCommand(() => undefined),
}));
vi.mock("#lib/api/generated/stateSpans.generated.remote.js", () => ({
  restoreStateSpan: remoteCommand(() => undefined),
}));

import { transformChartData } from "@nocturne/charts/core";
import type { ErroneousReadingsDay } from "#lib/api/index.js";
import Harness from "./ErrorDayCardHarness.test.svelte";

const day: ErroneousReadingsDay = {
  date: "2026-10-19",
  fromMills: Date.UTC(2026, 9, 19),
  toMills: Date.UTC(2026, 9, 20),
  episodes: [],
  isolatedReadingMills: [],
  invalidReadings: 0,
};

function transformed() {
  return transformChartData({
    maxBasalRate: 1,
    minIob: 0,
    maxIob: 2,
    maxCob: 20,
    thresholds: { low: 70, high: 180, veryLow: 54, veryHigh: 250 },
  });
}

let consoleError: ReturnType<typeof vi.spyOn> | undefined;

afterEach(() => {
  consoleError?.mockRestore();
  consoleError = undefined;
});

describe("ErrorDayCard chart readiness", () => {
  it("reports its chart ready once the data has arrived", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));
    const onChartReady = vi.fn();

    await render(Harness, { props: { day, expanded: true, onExpand: () => {}, onChartReady } });

    await vi.waitFor(() => expect(onChartReady).toHaveBeenCalledWith(true));
  });

  it("reports its chart ready when the read fails, so a page waiting on it stops waiting", async () => {
    getChartData.mockReturnValue(remoteQueryError(new Error("offline")));
    consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
    const onChartReady = vi.fn();

    await render(Harness, { props: { day, expanded: true, onExpand: () => {}, onChartReady } });

    await vi.waitFor(() => expect(onChartReady).toHaveBeenCalledWith(true));
  });
});
