import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const store = vi.hoisted(() => ({
  currentBG: 0,
  currentEntry: null as { mills: number; sgv?: number } | null,
  bgDelta: null as number | null,
  direction: "",
  lastUpdated: Date.now(),
  now: Date.now(),
  timeSinceReading: "",
  connectionUnavailable: false,
  currentReadingLoaded: true,
  entries: [] as unknown[],
  glucoseFailed: false,
  readFailed(...lists: string[]) {
    return this.glucoseFailed && lists.includes("glucose");
  },
}));

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => store,
  tryGetRealtimeStore: () => store,
}));

const summary = vi.hoisted(() => ({
  current: undefined as { mills: number; status: string } | undefined,
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => ({ current: summary.current })),
}));

// The sparkline is not under test: the value tile is.
vi.mock("#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js", () => ({
  createChartDataEngine: () => ({}),
}));
vi.mock("#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import SidebarGlucoseWidget from "./SidebarGlucoseWidget.svelte";
import CollapsedHarness from "./SidebarGlucoseWidgetCollapsedHarness.test.svelte";

function reading(mgdl: number) {
  const mills = Date.now();
  store.currentEntry = { mills, sgv: mgdl };
  store.currentBG = mgdl;
  store.lastUpdated = mills;
  store.now = mills;
  store.entries = [store.currentEntry];
}

describe("SidebarGlucoseWidget", () => {
  beforeEach(() => {
    store.glucoseFailed = false;
    store.currentEntry = null;
    store.currentBG = 0;
    store.bgDelta = null;
    store.entries = [];
    store.currentReadingLoaded = true;
    summary.current = undefined;
  });

  it("shows the current reading", async () => {
    reading(141);

    render(SidebarGlucoseWidget);

    await expect.element(page.getByText("141").first()).toBeInTheDocument();
  });

  it("shows no reading, not 0, when the newest reading has no value", async () => {
    reading(0);

    render(SidebarGlucoseWidget);

    await expect.element(page.getByText("No glucose reading").first()).toBeInTheDocument();
    expect(page.getByText("0", { exact: true }).elements()).toHaveLength(0);
  });

  it("says the readings did not load, not that there is no reading, when their read failed", async () => {
    store.glucoseFailed = true;

    render(SidebarGlucoseWidget);

    await expect
      .element(page.getByText("Could not load the glucose readings.").first())
      .toBeInTheDocument();
    expect(page.getByText("No glucose reading").elements()).toHaveLength(0);
  });

  it("shows no reading, not 0, when there are no readings", async () => {
    store.entries = [{ type: "mbg", mills: Date.now(), mbg: 120 }];

    render(SidebarGlucoseWidget);

    await expect.element(page.getByText("No glucose reading").first()).toBeInTheDocument();
    expect(page.getByText("0", { exact: true }).elements()).toHaveLength(0);
  });

  const rangeLabels = ["Very low", "Low", "In range", "High", "Very high", "Out of range"];

  it.each([
    GlucoseStatus.UrgentLow,
    GlucoseStatus.Low,
    GlucoseStatus.InRange,
    GlucoseStatus.High,
    GlucoseStatus.UrgentHigh,
  ])("shows no range text for a %s reading, expanded or collapsed", async (status) => {
    reading(141);
    store.bgDelta = 5;
    summary.current = { mills: store.currentEntry!.mills, status };

    const expanded = render(SidebarGlucoseWidget);
    const collapsed = render(CollapsedHarness);

    await expect.element(page.getByText("141").first()).toBeInTheDocument();
    await expect.element(page.getByText("+5").first()).toBeInTheDocument();
    for (const label of rangeLabels)
      expect(page.getByText(label, { exact: true }).elements()).toHaveLength(0);
    expect(expanded.container.textContent).not.toMatch(/range|low|high/i);
    expect(collapsed.container.textContent).not.toMatch(/range|low|high/i);
  });

  it("colours the tile by the server's range while naming none", async () => {
    const tileClass = async () => {
      const value = page.getByText("141").first();
      await expect.element(value).toBeInTheDocument();
      return value.element().closest("[class*='bg-']")?.className;
    };

    reading(141);
    const unclassified = render(SidebarGlucoseWidget);
    const neutral = await tileClass();
    unclassified.unmount();

    summary.current = { mills: store.currentEntry!.mills, status: GlucoseStatus.High };
    render(SidebarGlucoseWidget);

    expect(neutral).toBeDefined();
    expect(await tileClass()).not.toBe(neutral);
    expect(page.getByText("High", { exact: true }).elements()).toHaveLength(0);
  });
});
