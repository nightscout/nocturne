import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";

const store = vi.hoisted(() => {
  const now = Date.now();
  return {
    currentBG: 123,
    currentEntry: { mills: now, sgv: 123 } as {
      mills: number;
      sgv: number;
      outsideSensorRange?: string;
    },
    direction: "Flat",
    lastUpdated: now,
    now,
    timeSinceReading: "2m ago",
    connectionUnavailable: false,
    glucoseFailed: false,
    glucosePending: false,
    awaitsFirstRead(...lists: string[]) {
      return this.glucosePending && lists.includes("glucose");
    },
    glucoseRefused: false,
    readFailed(...lists: string[]) {
      return this.glucoseFailed && lists.includes("glucose");
    },
    readRefused(list: string) {
      return this.glucoseRefused && list === "glucose";
    },
  };
});

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => store,
  tryGetRealtimeStore: () => store,
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () =>
    remoteQuery(() => ({ current: { mills: store.now, sgv: 123, status: "InRange", delta: 5 } })),
}));

import CommandPaletteVitals from "./CommandPaletteVitals.svelte";

describe("CommandPaletteVitals", () => {
  beforeEach(() => {
    store.currentBG = 123;
    store.currentEntry = { mills: store.now, sgv: 123 };
    store.lastUpdated = store.now;
    store.connectionUnavailable = false;
    store.glucoseFailed = false;
    store.glucosePending = false;
    store.glucoseRefused = false;
  });

  it("shows the time since the last reading while connected", async () => {
    await render(CommandPaletteVitals);

    await expect.element(page.getByText("123")).toBeVisible();
    await expect.element(page.getByText("2m ago")).toBeVisible();
  });

  it.each([
    ["Below", 39, "LOW"],
    ["Above", 401, "HIGH"],
  ])(
    "shows a reading %s the range of the sensor as the word, not the number",
    async (outsideSensorRange, sgv, word) => {
      store.currentBG = sgv;
      store.currentEntry = { mills: store.now, sgv, outsideSensorRange };

      await render(CommandPaletteVitals);

      await expect.element(page.getByText(word, { exact: true })).toBeVisible();
      expect(page.getByText(String(sgv)).elements()).toHaveLength(0);
    }
  );

  it.each([
    [12, "1"],
    [13, "0.5"],
  ])("shows a reading %i minutes old at opacity %s", async (minutes, opacity) => {
    store.lastUpdated = store.now - minutes * 60_000;

    await render(CommandPaletteVitals);

    const value = page.getByText("123");
    await expect.element(value).toBeVisible();
    expect(getComputedStyle(value.element().parentElement!).opacity).toBe(opacity);
  });

  it.each([
    ["current", 0, 1],
    ["stale", 13, 0],
  ])(
    "shows the arrow and the change of a %s reading only while it is current",
    async (_name, minutes, shown) => {
      store.lastUpdated = store.now - minutes * 60_000;
      try {
        const { container } = await render(CommandPaletteVitals);

        await expect.element(page.getByText("123")).toBeVisible();
        expect(container.querySelectorAll("svg")).toHaveLength(shown);
        expect(page.getByText("+5").elements()).toHaveLength(shown);
      } finally {
        store.lastUpdated = store.now;
      }
    }
  );

  it("says the connection failed in place of the reading age", async () => {
    store.connectionUnavailable = true;

    await render(CommandPaletteVitals);

    await expect.element(page.getByText("Connection error")).toBeVisible();
    expect(page.getByText("2m ago").elements()).toHaveLength(0);
  });

  it("does not say there is no data while the first read is under way", async () => {
    store.currentBG = 0;
    store.glucosePending = true;

    await render(CommandPaletteVitals);

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("No data").elements()).toHaveLength(0);
  });

  it("says there is no data before the first reading", async () => {
    store.currentBG = 0;

    await render(CommandPaletteVitals);

    await expect.element(page.getByText("No data")).toBeVisible();
  });

  it("says the readings are not available, not that there is no data, when they are not shared", async () => {
    store.currentBG = 0;
    store.glucoseRefused = true;

    await render(CommandPaletteVitals);

    await expect.element(page.getByText("Not available with your access")).toBeVisible();
    expect(page.getByText("No data").elements()).toHaveLength(0);
  });

  it("says the readings did not load, not that there is no data, when their read failed", async () => {
    store.currentBG = 0;
    store.glucoseFailed = true;

    await render(CommandPaletteVitals);

    await expect.element(page.getByText("Could not load the glucose readings.")).toBeVisible();
    expect(page.getByText("No data").elements()).toHaveLength(0);
  });
});
