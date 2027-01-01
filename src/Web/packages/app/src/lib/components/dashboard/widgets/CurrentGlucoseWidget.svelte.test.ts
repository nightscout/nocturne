import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { GlucoseStatus } from "@nocturne/api-client";
import { flushSync } from "svelte";
import {
  releaseWatercolour,
  resetWatercolour,
} from "#lib/test-stubs/watercolour-deferral.svelte.js";

const now = Date.UTC(2026, 5, 14, 9, 30, 0);

const mocked = vi.hoisted(() => ({
  store: undefined as unknown,
  summary: undefined as unknown,
}));

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => mocked.store,
}));

const battery = vi.hoisted(() => ({ status: undefined as unknown }));

vi.mock("#lib/api/generated/batteries.generated.remote.js", () => ({
  getCurrentBatteryStatus: () => remoteQuery(() => battery.status),
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => mocked.summary),
}));

vi.mock("water-ui", async (importOriginal) => {
  const fake = await import("#lib/test-stubs/Watercolour.test-stub.svelte");
  return {
    ...(await importOriginal<typeof import("water-ui")>()),
    Artwork: fake.default,
    mountPlayer: fake.mountPlayer,
    bloomScene: fake.bloomScene,
  };
});

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

const store = $state({
  currentBG: 123,
  currentEntry: { mills: 0, sgv: 123 } as {
    mills: number;
    sgv: number;
    outsideSensorRange?: string;
  },
  lastUpdated: 0,
  now: 0,
  connectionStatus: "connected",
  entries: [{ mills: 0, sgv: 123 }],
  direction: "Flat",
  currentReadingLoaded: true,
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
});
mocked.store = store;

// No current status keeps the tile neutral, so it paints no wash.
const summary = $state<{
  current?: { mills: number; sgv: number; status: GlucoseStatus; delta?: number };
}>({});
mocked.summary = summary;

import { setGlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { PAIR_HOLD_MS } from "#lib/stores/current-glucose-status.svelte.js";
import { illustrations } from "#lib/stores/illustrations.svelte.js";
import CurrentGlucoseWidget from "./CurrentGlucoseWidget.svelte";

const tile = () => page.getByTestId("current-glucose-tile");

const uploaderBattery = {
  level: 62,
  display: "62%",
  status: "ok",
  devices: { uploader: {} },
  min: { isCharging: false },
};

describe("CurrentGlucoseWidget", () => {
  beforeEach(() => {
    store.glucoseFailed = false;
    store.currentBG = 123;
    store.currentEntry = { mills: now - 2 * 60_000, sgv: 123 };
    store.lastUpdated = now - 2 * 60_000;
    store.now = now;
    battery.status = undefined;
    summary.current = undefined;
    setGlucoseUnits("mg/dl");
    releaseWatercolour();
  });

  // The units persist to localStorage, which later test files in the browser run share.
  afterEach(() => {
    illustrations.current = "animated";
    setGlucoseUnits("mg/dl");
  });

  it.each([
    ["Below", 39, "LOW"],
    ["Above", 401, "HIGH"],
  ])(
    "shows %s the sensor's range as the word, with no number and no unit",
    async (side, sgv, word) => {
      store.currentBG = sgv;
      store.currentEntry = { mills: now - 2 * 60_000, sgv, outsideSensorRange: side };
      await render(CurrentGlucoseWidget);

      await expect.element(tile()).toMatchTextContent(word);
      await expect.element(tile()).not.toMatchTextContent(String(sgv));
      await expect.element(tile()).not.toMatchTextContent("mg/dL");
      expect(page.getByText("stable", { exact: true }).elements()).toHaveLength(0);
    }
  );

  it("keeps a trend that is not flat beside HIGH", async () => {
    store.currentBG = 401;
    store.direction = "SingleUp";
    store.currentEntry = { mills: now - 2 * 60_000, sgv: 401, outsideSensorRange: "Above" };
    await render(CurrentGlucoseWidget);

    await expect.element(page.getByText("rising", { exact: true })).toBeInTheDocument();
    store.direction = "Flat";
  });

  it("shows the number of a reading that says nothing of the sensor's range", async () => {
    store.currentBG = 401;
    store.currentEntry = { mills: now - 2 * 60_000, sgv: 401 };
    await render(CurrentGlucoseWidget);

    await expect.element(tile()).toMatchTextContent("401");
    await expect.element(tile()).toMatchTextContent("mg/dL");
  });

  it("lays the still wash over the range fill at once under the Still preference", async () => {
    resetWatercolour();
    illustrations.current = "still";
    summary.current = { ...store.currentEntry, status: GlucoseStatus.High };
    await render(CurrentGlucoseWidget);

    await expect.element(page.getByTestId("artwork-wash")).toBeInTheDocument();
  });

  it("keeps the flat range fill with illustrations off", async () => {
    illustrations.current = "off";
    summary.current = { ...store.currentEntry, status: GlucoseStatus.High };
    await render(CurrentGlucoseWidget);

    const indicator = () => tile().element().querySelector('[data-slot="glucose-value-indicator"]');
    await vi.waitFor(() => expect(indicator()?.innerHTML).toContain("bg-glucose-high"));
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(page.getByTestId("artwork-wash").elements()).toHaveLength(0);
    expect(page.getByTestId("glucose-tile-bloom").elements()).toHaveLength(0);
  });

  it("lays the wash's still over the reading on screen at once, and blooms the next reading once the engine window is over", async () => {
    resetWatercolour();
    summary.current = { ...store.currentEntry, status: GlucoseStatus.High };
    await render(CurrentGlucoseWidget);

    await expect.element(page.getByTestId("artwork-wash")).toBeInTheDocument();
    expect(page.getByTestId("glucose-tile-bloom").elements()).toHaveLength(0);

    releaseWatercolour();
    const next = store.currentEntry.mills + 5 * 60_000;
    store.currentEntry = { mills: next, sgv: 60 };
    store.currentBG = 60;
    store.lastUpdated = next;
    store.now = next + 60_000;
    summary.current = { mills: next, sgv: 60, status: GlucoseStatus.Low };

    await expect.element(page.getByTestId("glucose-tile-bloom")).toBeInTheDocument();
  });

  it("shows the reading with its unit, trend, change and age, and no range text", async () => {
    summary.current = { ...store.currentEntry, status: GlucoseStatus.Low, delta: 4 };
    await render(CurrentGlucoseWidget);

    await expect.element(tile()).toMatchTextContent(/^123\s*stable\s*mg\/dL$/);
    await expect.element(page.getByText("+4", { exact: true })).toBeVisible();
    await expect.element(page.getByText(/2\s?m(in\.?)? ago/)).toBeVisible();
  });

  it("shows no reading, with no trend or change, when the newest reading has no value", async () => {
    store.currentBG = 0;
    summary.current = { ...store.currentEntry, status: GlucoseStatus.Unknown, delta: 4 };
    await render(CurrentGlucoseWidget);

    await expect.element(tile()).toMatchTextContent(/^No glucose reading\s*—$/);
    await expect.element(page.getByText("+4", { exact: true })).not.toBeInTheDocument();
  });

  it("says the readings did not load, not that there is no reading, when their read failed", async () => {
    store.currentBG = 0;
    store.glucoseFailed = true;
    await render(CurrentGlucoseWidget);

    await expect
      .element(tile())
      .toMatchTextContent(/^Could not load the glucose readings\.\s*\u2014$/);
    expect(page.getByText("No glucose reading").elements()).toHaveLength(0);
  });

  it("shows no change while the server has none for the reading", async () => {
    const { container } = await render(CurrentGlucoseWidget);

    await expect.element(tile()).toMatchTextContent(/^123\s*stable\s*mg\/dL$/);
    expect(container.textContent).not.toMatch(/[+-]\d|mg\/dL.*mg\/dL/s);
  });

  it.each([
    [12 * 60_000, 0],
    [12 * 60_000 + 1, 1],
  ])("marks a reading %d ms old as stale %d times", async (age, marks) => {
    store.lastUpdated = now - age;
    await render(CurrentGlucoseWidget);

    await expect.element(tile()).toMatchTextContent(/123/);
    expect(page.getByText("Stale reading").elements()).toHaveLength(marks);
  });

  it("drops the trend and change of a stale reading but keeps its age", async () => {
    summary.current = { ...store.currentEntry, status: GlucoseStatus.High, delta: 4 };
    store.lastUpdated = now - 30 * 60_000;
    await render(CurrentGlucoseWidget);

    await expect.element(page.getByText(/30\s?m(in\.?)? ago/)).toBeVisible();
    await expect.element(tile()).toMatchTextContent(/^123\s*mg\/dL$/);
    await expect.element(page.getByText("+4", { exact: true })).not.toBeInTheDocument();
  });

  it("gives a stale reading no range color, and no change beside the battery", async () => {
    battery.status = uploaderBattery;
    summary.current = { ...store.currentEntry, status: GlucoseStatus.High, delta: 4 };
    store.lastUpdated = now - 13 * 60_000;
    await render(CurrentGlucoseWidget);

    await expect.element(page.getByText("62%")).toBeVisible();
    expect(page.getByText("+4", { exact: true }).elements()).toHaveLength(0);
    const value = tile().element().querySelector('[data-slot="glucose-value-indicator"] > div');
    expect(value).toHaveClass("bg-muted");
  });

  it("shows the uploader battery, named for a screen reader, beside the change", async () => {
    battery.status = uploaderBattery;
    await render(CurrentGlucoseWidget);

    await expect.element(page.getByText("62%")).toBeVisible();
    await expect.element(page.getByText("Uploader battery", { exact: true })).toBeInTheDocument();
  });

  it("keeps the grey wash while a new reading in the same range waits for its status", async () => {
    const first = store.currentEntry.mills;
    summary.current = { mills: first, sgv: 123, status: GlucoseStatus.High };
    await render(CurrentGlucoseWidget);
    await expect.element(page.getByTestId("artwork-wash")).toBeInTheDocument();
    const firstWash = page.getByTestId("artwork-wash").element();

    const second = first + 5 * 60_000;
    store.currentEntry = { mills: second, sgv: 130 };
    store.currentBG = 130;
    store.lastUpdated = second;
    store.now = second + 60_000;

    await expect.element(tile()).toMatchTextContent(/^123/);
    expect(page.getByTestId("artwork-wash").element()).toBe(firstWash);

    summary.current = { mills: second, sgv: 130, status: GlucoseStatus.High };

    await expect.element(tile()).toMatchTextContent(/^130/);
    await expect.element(page.getByTestId("artwork-wash")).toBeInTheDocument();
    await expect.element(page.getByTestId("glucose-tile-bloom")).not.toBeInTheDocument();
  });

  it("speaks a new reading once, with its range, even when its range comes after the hold", async () => {
    await page.viewport(1280, 900);
    const first = store.currentEntry.mills;
    summary.current = { mills: first, sgv: 123, status: GlucoseStatus.InRange };
    await render(CurrentGlucoseWidget);
    const region = page.getByRole("status");
    await expect.element(region).toMatchTextContent("123 mg/dL, trend stable, In range");

    const spoken: string[] = [];
    const observer = new MutationObserver(() => spoken.push(region.element().textContent ?? ""));
    observer.observe(region.element(), { childList: true, characterData: true, subtree: true });

    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    try {
      const second = first + 5 * 60_000;
      store.currentEntry = { mills: second, sgv: 190 };
      store.currentBG = 190;
      store.lastUpdated = second;
      store.now = second + 60_000;
      flushSync();
      vi.advanceTimersByTime(PAIR_HOLD_MS);
      flushSync();
    } finally {
      vi.useRealTimers();
    }
    await expect.element(tile()).toMatchTextContent(/^190/);
    await expect.element(region).toMatchTextContent("");

    summary.current = { ...store.currentEntry, status: GlucoseStatus.High };

    await expect.element(region).toMatchTextContent("190 mg/dL, trend stable, High");
    observer.disconnect();
    expect(spoken.filter((text) => text.includes("190"))).toEqual([
      "190 mg/dL, trend stable, High",
    ]);
  });

  it("speaks the first reading once, when its range arrives, not before", async () => {
    await page.viewport(1280, 900);
    await render(CurrentGlucoseWidget);
    await expect.element(tile()).toMatchTextContent(/^123/);
    const region = page.getByRole("status");
    await expect.element(region).toMatchTextContent("");

    const spoken: string[] = [];
    const observer = new MutationObserver(() => spoken.push(region.element().textContent ?? ""));
    observer.observe(region.element(), { childList: true, characterData: true, subtree: true });
    summary.current = { ...store.currentEntry, status: GlucoseStatus.InRange };

    await expect.element(region).toMatchTextContent("123 mg/dL, trend stable, In range");
    observer.disconnect();
    expect(spoken).toEqual(["123 mg/dL, trend stable, In range"]);
  });

  it("drops the row under the tile when a stale reading has no battery to show", async () => {
    store.lastUpdated = now - 30 * 60_000;
    await render(CurrentGlucoseWidget);
    await expect.element(page.getByText(/30\s?m(in\.?)? ago/)).toBeVisible();

    await expect.element(tile()).toBeVisible();
    const tileBottom = tile().element().getBoundingClientRect().bottom;
    const contentBottom = tile().element().parentElement!.getBoundingClientRect().bottom;
    expect(contentBottom - tileBottom).toBeLessThan(1);
  });

  it("says a stale reading is stale to a screen reader", async () => {
    store.lastUpdated = now - 30 * 60_000;
    await render(CurrentGlucoseWidget);

    await expect.element(page.getByText("Stale reading")).toBeInTheDocument();
  });

  it.each(["mg/dl", "mmol"] as const)("keeps the %s tile inside a narrow cell", async (units) => {
    setGlucoseUnits(units);
    store.currentBG = units === "mmol" ? 222 : 123;
    for (const width of [155, 200, 240, 320, 440]) {
      const { container, unmount } = await render(CurrentGlucoseWidget);
      container.style.width = `${width}px`;
      await expect.element(tile()).toBeVisible();

      const value = tile()
        .element()
        .querySelector<HTMLElement>('[data-slot="glucose-value-indicator"] > div')!;
      const box = value.getBoundingClientRect();
      const cell = container.getBoundingClientRect();
      const label = `${units} ${width}px`;

      expect(value.scrollWidth, label).toBeLessThanOrEqual(value.clientWidth);
      expect(box.right, label).toBeLessThanOrEqual(cell.right);
      for (const child of value.querySelectorAll("*")) {
        expect(child.getBoundingClientRect().right, label).toBeLessThanOrEqual(box.right + 0.5);
      }
      unmount();
    }
    store.currentBG = 123;
  });
});
