import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const store = vi.hoisted(() => ({
  currentBG: 0,
  currentEntry: null as { mills: number; sgv?: number; outsideSensorRange?: string } | null,
  direction: "",
  lastUpdated: Date.now(),
  now: Date.now(),
  timeSinceReading: "",
  connectionUnavailable: false,
  currentReadingLoaded: true,
  entries: [] as unknown[],
  glucoseFailed: false,
  glucoseRefused: false,
  readFailed(...lists: string[]) {
    return this.glucoseFailed && lists.includes("glucose");
  },
  readRefused(list: string) {
    return this.glucoseRefused && list === "glucose";
  },
  awaitsFirstRead() {
    return !this.glucoseRefused && !this.currentReadingLoaded;
  },
}));

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => store,
  tryGetRealtimeStore: () => store,
}));

const summary = vi.hoisted(() => ({
  current: undefined as
    | { mills: number; sgv?: number; status?: string; delta?: number }
    | undefined,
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
  const arrows = (container: HTMLElement) => container.querySelectorAll(".lucide-arrow-up").length;

  beforeEach(() => {
    store.glucoseFailed = false;
    store.currentEntry = null;
    store.currentBG = 0;
    store.direction = "";
    store.entries = [];
    store.currentReadingLoaded = true;
    summary.current = undefined;
  });

  it("shows the current reading", async () => {
    reading(141);

    await render(SidebarGlucoseWidget);

    await expect.element(page.getByText("141").first()).toBeInTheDocument();
  });

  it.each([
    ["Below", 39, "LOW"],
    ["Above", 401, "HIGH"],
  ])(
    "shows a reading %s the range of the sensor as the word with no flat arrow, expanded and collapsed",
    async (outsideSensorRange, sgv, word) => {
      reading(sgv);
      store.currentEntry = { ...store.currentEntry!, outsideSensorRange };
      store.direction = "Flat";

      const { container } = await render(SidebarGlucoseWidget);

      await expect.element(page.getByText(word, { exact: true }).first()).toBeInTheDocument();
      expect(page.getByText(word, { exact: true }).elements()).toHaveLength(2);
      expect(page.getByText(String(sgv)).elements()).toHaveLength(0);
      expect(arrows(container)).toBe(0);
    }
  );

  it("shows no reading, not 0, when the newest reading has no value", async () => {
    reading(0);

    await render(SidebarGlucoseWidget);

    await expect.element(page.getByText("No glucose reading").first()).toBeInTheDocument();
    expect(page.getByText("0", { exact: true }).elements()).toHaveLength(0);
  });

  it("says the readings did not load, not that there is no reading, when their read failed", async () => {
    store.glucoseFailed = true;

    await render(SidebarGlucoseWidget);

    await expect
      .element(page.getByText("Could not load the glucose readings.").first())
      .toBeInTheDocument();
    expect(page.getByText("No glucose reading").elements()).toHaveLength(0);
  });

  it("shows no reading, not 0, when there are no readings", async () => {
    store.entries = [{ type: "mbg", mills: Date.now(), mbg: 120 }];

    await render(SidebarGlucoseWidget);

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
    summary.current = { ...store.currentEntry!, status, delta: 5 };

    const expanded = await render(SidebarGlucoseWidget);
    const collapsed = await render(CollapsedHarness);

    await expect.element(page.getByText("141").first()).toBeInTheDocument();
    await expect.element(page.getByText("+5").first()).toBeInTheDocument();
    for (const label of rangeLabels)
      expect(page.getByText(label, { exact: true }).elements()).toHaveLength(0);
    expect(expanded.container.textContent).not.toMatch(/range|low|high/i);
    expect(collapsed.container.textContent).not.toMatch(/range|low|high/i);
  });

  it.each([
    ["TripleUp", 3],
    ["DoubleUp", 2],
    ["Flat", 1],
    ["SingleDown", 1],
    ["TripleDown", 3],
  ])("draws the %s arrow with or without a change, expanded and collapsed", async (name, count) => {
    reading(141);
    store.direction = name;

    for (const mount of [() => render(SidebarGlucoseWidget), () => render(CollapsedHarness)]) {
      for (const delta of [undefined, 5]) {
        summary.current = { ...store.currentEntry!, delta };
        const { container, unmount } = await mount();
        await expect.element(page.getByText("141").first()).toBeInTheDocument();
        const states = container.querySelectorAll("[data-slot='glucose-value-indicator']").length;
        expect(states).toBeGreaterThan(0);
        expect(arrows(container)).toBe(count * states);
        unmount();
      }
    }
  });

  it("shows an unknown direction as unknown, not as a flat arrow", async () => {
    reading(141);
    summary.current = { ...store.currentEntry!, delta: 0 };

    const { container } = await render(SidebarGlucoseWidget);

    await expect.element(page.getByText("?", { exact: true }).first()).toBeInTheDocument();
    expect(arrows(container)).toBe(0);
  });

  it("shows no change, not 0, when the server serves none", async () => {
    reading(141);
    store.direction = "Flat";
    summary.current = { ...store.currentEntry! };

    const { container } = await render(SidebarGlucoseWidget);

    await expect.element(page.getByText("141").first()).toBeInTheDocument();
    expect(container.textContent).not.toMatch(/[+-]\d/);
    expect(page.getByText("0", { exact: true }).elements()).toHaveLength(0);
  });

  it.each([
    [12 * 60_000, true],
    [12 * 60_000 + 1, false],
  ])("a reading %d ms old keeps its arrow: %s", async (age, kept) => {
    reading(141);
    store.direction = "Flat";
    store.now = store.lastUpdated + age;

    const { container } = await render(SidebarGlucoseWidget);

    await expect.element(page.getByText("141").first()).toBeInTheDocument();
    expect(arrows(container) > 0).toBe(kept);
  });

  it("gives a stale reading no range color, expanded and collapsed", async () => {
    reading(141);
    summary.current = { ...store.currentEntry!, status: GlucoseStatus.High };
    store.now = store.lastUpdated + 13 * 60_000;

    await render(SidebarGlucoseWidget);

    const tiles = page.getByText("141", { exact: true });
    await expect.element(tiles.nth(0)).toHaveClass("bg-muted");
    await expect.element(tiles.nth(1)).toHaveClass("bg-muted");
  });

  it("colours the tile by the server's range while naming none", async () => {
    const tileClass = async () => {
      const value = page.getByText("141").first();
      await expect.element(value).toBeInTheDocument();
      return value.element().closest("[class*='bg-']")?.className;
    };

    reading(141);
    const unclassified = await render(SidebarGlucoseWidget);
    const neutral = await tileClass();
    unclassified.unmount();

    summary.current = { ...store.currentEntry!, status: GlucoseStatus.High };
    await render(SidebarGlucoseWidget);

    expect(neutral).toBeDefined();
    expect(await tileClass()).not.toBe(neutral);
    expect(page.getByText("High", { exact: true }).elements()).toHaveLength(0);
  });
});
