import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const store = vi.hoisted(() => {
  const now = Date.now();
  return {
    currentBG: 123,
    currentEntry: { mills: now, sgv: 123 },
    direction: "Flat",
    lastUpdated: now,
    now,
    connectionUnavailable: false,
    glucoseFailed: false,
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

const summary = vi.hoisted(() => ({
  current: undefined as { mills: number; sgv: number; status: string } | undefined,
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
    summary.current = undefined;
  });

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

  it("says the connection failed in place of the reading age", async () => {
    store.connectionUnavailable = true;

    await render(Harness);

    await expect.element(page.getByText("Connection error")).toBeVisible();
  });
});
