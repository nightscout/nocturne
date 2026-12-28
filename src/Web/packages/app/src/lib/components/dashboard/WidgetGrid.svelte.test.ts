import { pendingQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { WidgetId } from "@nocturne/api-client";
import { DEFAULT_TOP_WIDGETS, type TopWidgetId } from "./widget-registry";

const { store } = vi.hoisted(() => {
  const now = Date.UTC(2026, 5, 14, 9, 30, 0);
  return {
    store: {
      lastUpdated: now,
      now,
      connectionPresentation: "pending",
      connectionError: null,
      connectionStats: { messageCount: 0 },
      entries: [],
      carbIntakes: [],
      trackerInstances: [],
      trackerDefinitions: [],
      readFailed: () => false,
      readRefused: () => false,
      lacksRowsSince: () => false,
      awaitsFirstRead: () => false,
    },
  };
});

vi.mock("#lib/stores/realtime-store.svelte.js", async () => {
  const { tenantThresholds } = await import("#lib/test-stubs/tenant-thresholds.js");
  return {
    getRealtimeStore: () => store,
    tryGetRealtimeStore: () => store,
    tenantChartThresholds: tenantThresholds(),
  };
});
vi.mock("#lib/api/generated/batteries.generated.remote.js", () => ({
  getCurrentBatteryStatus: () => pendingQuery(),
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getMultiPeriodStatistics: () => pendingQuery(),
}));

import WidgetGrid from "./WidgetGrid.svelte";

/** Imported with the grid, so they show no placeholder while a component loads. */
const WITH_THE_GRID: TopWidgetId[] = [WidgetId.BgDelta, WidgetId.TirChart, WidgetId.Tdd];

const cellHeights = (container: HTMLElement) =>
  [...container.querySelectorAll<HTMLElement>("[data-slot=card] section")].map(
    (cell) => cell.getBoundingClientRect().height
  );

describe("WidgetGrid", () => {
  it.each([
    ["the default widgets", DEFAULT_TOP_WIDGETS],
    ["the reading widgets", [WidgetId.BgDelta, WidgetId.LastUpdated, WidgetId.Clock]],
    ["the status widgets", [WidgetId.ConnectionStatus, WidgetId.Meals, WidgetId.Trackers]],
    ["the daily summary", [WidgetId.DailySummary]],
  ] as [string, TopWidgetId[]][])(
    "holds each cell of %s at its loaded height while the components load, in three columns and in one",
    async (_name, widgets) => {
      for (const width of [1440, 375]) {
        await page.viewport(width, 900);
        // render() mounts before its first await, by which time the components may have loaded.
        const rendering = render(WidgetGrid, { widgets });
        const loaded = widgets.filter((id) => !WITH_THE_GRID.includes(id));
        expect(page.getByText("Loading").elements()).toHaveLength(loaded.length);
        const placeholderHeights = cellHeights(document.body);
        const { container, unmount } = await rendering;

        // The first test in a cold run also waits on the widgets' first dynamic imports,
        // which outlast waitFor's 1 s default.
        await vi.waitFor(() => expect(page.getByText("Loading").elements()).toHaveLength(0), {
          timeout: 10_000,
        });

        expect(cellHeights(container)).toEqual(placeholderHeights);
        await unmount();
      }
    }
  );
});
