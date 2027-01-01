import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { GlucoseStatus } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const mocked = vi.hoisted(() => ({ store: undefined as unknown }));

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => mocked.store,
  tryGetRealtimeStore: () => mocked.store,
}));

const now = Date.now();
const store = $state({
  currentBG: 123,
  currentEntry: { mills: now, sgv: 123 } as {
    mills: number;
    sgv: number;
    outsideSensorRange?: string;
  },
  direction: "Flat",
  lastUpdated: now,
  now,
  connectionUnavailable: false,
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

const summary = vi.hoisted(() => ({
  current: undefined as { mills: number; sgv: number; status: string; delta?: number } | undefined,
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => ({ current: summary.current })),
}));

import Harness from "./MobileHeaderHarness.test.svelte";

describe("MobileHeader", () => {
  beforeEach(async () => {
    // The header shows only below the md breakpoint.
    await page.viewport(400, 800);
    store.connectionUnavailable = false;
    store.glucoseFailed = false;
    store.currentBG = 123;
    store.currentEntry = { mills: store.now, sgv: 123 };
    store.direction = "Flat";
    store.lastUpdated = store.now;
    summary.current = undefined;
  });

  /** The arrows drawn beside the tile, by the name of their icon. */
  const arrows = () =>
    Array.from(document.querySelectorAll("header .first-reading svg")).map(
      (icon) => icon.getAttribute("class")?.match(/lucide-(arrow-[a-z-]+)/)?.[1]
    );

  it("says the readings did not load, not that there is no reading, when their read failed", async () => {
    store.currentBG = 0;
    store.currentEntry = null as never;
    store.glucoseFailed = true;

    await render(Harness);

    await expect
      .element(page.getByText("Could not load the glucose readings."))
      .toBeInTheDocument();
    expect(page.getByText("No glucose reading").elements()).toHaveLength(0);
  });

  it("shows no reading, not 0 or a skeleton, when the newest reading has no value", async () => {
    store.currentBG = 0;
    store.currentEntry = { mills: store.now, sgv: 0 };

    await render(Harness);

    await expect.element(page.getByText("No glucose reading")).toBeInTheDocument();
    await expect.element(page.getByText("—", { exact: true })).toBeVisible();
    expect(page.getByText("0", { exact: true }).elements()).toHaveLength(0);
  });

  it("shows the current reading", async () => {
    await render(Harness);

    await expect.element(page.getByText("123", { exact: true })).toBeVisible();
    expect(page.getByText("Connection error").elements()).toHaveLength(0);
  });

  it.each([
    [GlucoseStatus.Low, "Low"],
    [GlucoseStatus.InRange, "In range"],
    [GlucoseStatus.High, "High"],
  ])(
    "speaks the reading, its direction in words and its %s range, and shows no range text",
    async (status, label) => {
      summary.current = { ...store.currentEntry, status };
      await render(Harness);

      await expect
        .element(page.getByRole("status"))
        .toMatchTextContent(`123 mg/dL, trend stable, ${label}`);
      await expect.element(page.getByText("123", { exact: true })).toBeVisible();
      expect(page.getByText(label, { exact: true }).elements()).toHaveLength(0);
    }
  );

  it.each([
    ["Below", 39, "LOW"],
    ["Above", 401, "HIGH"],
  ])(
    "shows a reading %s the range of the sensor as the word, with no number and no flat arrow",
    async (outsideSensorRange, sgv, word) => {
      store.currentBG = sgv;
      store.currentEntry = { mills: store.now, sgv, outsideSensorRange };

      await render(Harness);

      await expect.element(page.getByText(word, { exact: true })).toBeVisible();
      expect(page.getByText(String(sgv)).elements()).toHaveLength(0);
      expect(arrows()).toEqual([]);
    }
  );

  it("shows the arrow and the change of a current reading", async () => {
    summary.current = { ...store.currentEntry, status: GlucoseStatus.High, delta: 4 };

    await render(Harness);

    await expect.element(page.getByText("+4", { exact: true })).toBeVisible();
    expect(arrows()).toEqual(["arrow-right"]);
  });

  it("shows a stale reading with no range color, arrow or change, and does not speak it", async () => {
    summary.current = { ...store.currentEntry, status: GlucoseStatus.High, delta: 4 };
    store.lastUpdated = store.now - 13 * 60_000;

    await render(Harness);

    await expect.element(page.getByText("13m ago")).toBeVisible();
    await expect.element(page.getByText("123", { exact: true })).toHaveClass("bg-muted");
    expect(page.getByText("+4", { exact: true }).elements()).toHaveLength(0);
    expect(arrows()).toEqual([]);
    await expect.element(page.getByRole("status")).toMatchTextContent("");
  });

  it("keeps the arrow with the reading it belongs to while the next one waits for its status", async () => {
    summary.current = { ...store.currentEntry, status: GlucoseStatus.InRange };
    await render(Harness);
    await expect.element(page.getByText("123", { exact: true })).toBeVisible();

    store.currentEntry = { mills: store.now + 60_000, sgv: 180 };
    store.currentBG = 180;
    store.direction = "DoubleUp";
    flushSync();

    await expect.element(page.getByText("123", { exact: true })).toBeVisible();
    expect(arrows()).toEqual(["arrow-right"]);
  });

  it("says the connection failed in place of the reading age", async () => {
    store.connectionUnavailable = true;

    await render(Harness);

    await expect.element(page.getByText("Connection error")).toBeVisible();
  });
});
