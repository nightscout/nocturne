import { render } from "vitest-browser-svelte";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const getCurrentTherapyState = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/browser-clients.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/api/browser-clients.js")>()),
  currentTherapyStateClient: () => ({ getCurrentTherapyState }),
}));
vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => ({ current: undefined })),
}));
vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: vi.fn() }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));

import { GLUCOSE_NEUTRAL_COLOR } from "@nocturne/charts/core";
import { chartLineColorMode } from "#lib/stores/appearance-store.svelte.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import Harness from "./SidebarGlucoseChartHarness.test.svelte";

const entries = [40, 60, 120, 200, 300].map((sgv, i) => ({
  _id: `e-${i}`,
  type: "sgv" as const,
  mills: Date.now() - (i + 1) * 5 * 60_000,
  sgv,
}));

const readTherapyState = (store: RealtimeStore) =>
  (
    store as unknown as { refreshCurrentTherapyState(): Promise<void> }
  ).refreshCurrentTherapyState();

const plotOf = (container: HTMLElement) =>
  [...container.querySelectorAll("svg.lc-layout-svg")].map((svg) => svg.outerHTML).join("");
const RANGE_COLOUR = /glucose-(very-)?(low|high|in-range)/;

describe("the sidebar's glucose chart", () => {
  beforeEach(() => {
    chartLineColorMode.current = "threshold";
    getCurrentTherapyState.mockReset();
  });

  it("draws no bands and one neutral line after a failed read, and the person's own ranges after a later one, which a failed re-read keeps", async () => {
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    let store!: RealtimeStore;
    const { container } = await render(Harness, {
      entries,
      onstore: (s: RealtimeStore) => (store = s),
    });
    getCurrentTherapyState.mockRejectedValue(new Error("offline"));
    await readTherapyState(store);

    await expect.poll(() => plotOf(container)).toContain(GLUCOSE_NEUTRAL_COLOR);
    expect(store.readFailed("therapyState")).toBe(true);
    expect(plotOf(container)).not.toMatch(RANGE_COLOUR);
    expect(container.querySelectorAll(".lc-rule-y-line")).toHaveLength(0);

    getCurrentTherapyState.mockResolvedValue({
      thresholds: {
        veryLow: 60,
        low: 80,
        high: 150,
        veryHigh: 210,
        targetLow: 100,
        targetHigh: 100,
      },
    });
    await readTherapyState(store);

    await expect.poll(() => plotOf(container)).toMatch(RANGE_COLOUR);
    const stopColours = [...container.querySelectorAll("linearGradient stop")].map((stop) =>
      stop.getAttribute("stop-color")
    );
    expect(stopColours).toContain("var(--glucose-very-high)");
    const own = plotOf(container);
    expect(own).not.toContain(`stroke="${GLUCOSE_NEUTRAL_COLOR}"`);
    expect(container.querySelectorAll(".lc-rule-y-line").length).toBeGreaterThan(1);

    getCurrentTherapyState.mockRejectedValue(new Error("offline"));
    await readTherapyState(store);
    expect(getCurrentTherapyState).toHaveBeenCalledTimes(3);
    expect(plotOf(container)).toMatch(RANGE_COLOUR);
    error.mockRestore();
  });
});
