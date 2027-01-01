import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const now = Date.UTC(2026, 5, 14, 9, 30, 0);
const MINUTE = 60_000;

const mocked = vi.hoisted(() => ({
  store: undefined as unknown,
  summary: undefined as unknown,
  battery: undefined as unknown,
}));

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => mocked.store,
}));

vi.mock("#lib/api/generated/batteries.generated.remote.js", () => ({
  getCurrentBatteryStatus: () => remoteQuery(() => mocked.battery),
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => mocked.summary),
}));

const store = $state({
  currentBG: 0,
  currentEntry: undefined as { mills: number; sgv: number } | undefined,
  lastUpdated: null as number | null,
  now,
  direction: "",
  currentReadingLoaded: true,
  connectionUnavailable: false,
  failed: false,
  refused: false,
  readFailed() {
    return this.failed;
  },
  readRefused() {
    return this.refused;
  },
  awaitsFirstRead() {
    return !this.refused && !this.currentReadingLoaded;
  },
});
mocked.store = store;

const summary = $state<{ current?: object; staleAfterMills?: number }>({});
mocked.summary = summary;

import CurrentGlucoseField from "./CurrentGlucoseField.svelte";

function holds(sgv: number, ageMinutes: number, status?: GlucoseStatus) {
  const mills = now - ageMinutes * MINUTE;
  store.currentBG = sgv;
  store.currentEntry = { mills, sgv };
  store.lastUpdated = mills;
  store.direction = "FortyFiveUp";
  summary.current = status && { mills, sgv, status, delta: 7 };
}

const field = () => document.querySelector<HTMLElement>('[data-slot="glucose-field"]')!;
const part = (name: string) => page.getByTestId(`field-${name}`);

describe("CurrentGlucoseField", () => {
  beforeEach(() => {
    Object.assign(store, {
      currentBG: 0,
      currentEntry: undefined,
      lastUpdated: null,
      now,
      currentReadingLoaded: true,
      connectionUnavailable: false,
      failed: false,
      refused: false,
    });
    summary.current = undefined;
    summary.staleAfterMills = undefined;
    mocked.battery = undefined;
  });

  it("shows the store's reading with the server's range, change and the battery", async () => {
    holds(214, 2, GlucoseStatus.High);
    mocked.battery = {
      level: 12,
      status: "urgent",
      devices: { uploader: {} },
      min: { battery: 12 },
    };
    await render(CurrentGlucoseField);

    expect(field().dataset.tone).toBe("high");
    await expect
      .element(page.getByRole("img"))
      .toHaveAccessibleName(
        "Current glucose: 214 mg/dL, High, rising slowly, +7, 2 min ago, Uploader battery 12%"
      );
    await expect.element(part("battery-low")).toBeVisible();
  });

  it("goes grey with no trend once the reading passes the server's limit, by its age alone", async () => {
    holds(112, 5, GlucoseStatus.InRange);
    summary.staleAfterMills = 6 * MINUTE;
    await render(CurrentGlucoseField);
    expect(field().dataset.tone).toBe("in-range");

    store.now = now + 2 * MINUTE;
    await expect.element(part("word")).toHaveTextContent("Old reading");
    expect(field().dataset.tone).toBe("old");
    await expect.element(part("arrow")).not.toBeInTheDocument();
  });

  it("takes the server's word that a reading is old, and does not speak it", async () => {
    holds(112, 2, GlucoseStatus.Stale);
    await render(CurrentGlucoseField);

    await expect.element(part("word")).toHaveTextContent("Old reading");
    await expect.element(part("arrow")).not.toBeInTheDocument();
    await expect.element(page.getByRole("status")).toMatchTextContent(/^$/);
  });

  it("keeps an old reading old while it is held for a newer one without a status", async () => {
    holds(112, 14, GlucoseStatus.InRange);
    await render(CurrentGlucoseField);
    await expect.element(part("word")).toHaveTextContent("Old reading");

    const mills = now - 5 * MINUTE;
    store.currentBG = 130;
    store.currentEntry = { mills, sgv: 130 };
    store.lastUpdated = mills;
    await expect.element(part("value")).toHaveTextContent("112");
    expect(field().dataset.tone).toBe("old");
    await expect.element(part("arrow")).not.toBeInTheDocument();

    summary.current = { mills, sgv: 130, status: GlucoseStatus.InRange, delta: 3 };
    await expect.element(part("value")).toHaveTextContent("130");
    expect(field().dataset.tone).toBe("in-range");
  });

  it("holds a placeholder until the page has read a reading, then says there is none", async () => {
    store.currentReadingLoaded = false;
    await render(CurrentGlucoseField);
    await expect.element(page.getByRole("img")).toHaveAccessibleName("Current glucose: Loading");

    store.currentReadingLoaded = true;
    await expect.element(part("word")).toHaveTextContent("No reading");
    await expect.element(part("value")).toMatchTextContent(/^–$/);
  });

  it("shows a reading stored without a value as no reading, never as 0", async () => {
    holds(0, 2, GlucoseStatus.Unknown);
    await render(CurrentGlucoseField);

    await expect.element(part("value")).toMatchTextContent(/^–$/);
    await expect.element(part("word")).toHaveTextContent("No reading");
    expect(field().textContent).not.toMatch(/\b0\b|24 hours/);
  });

  it.each([
    ["refused", "Glucose is not shared"],
    ["failed", "Glucose could not be loaded"],
  ] as const)("gives the reason when the read was %s", async (how, reason) => {
    store[how] = true;
    await render(CurrentGlucoseField);

    await expect.element(part("word")).toHaveTextContent(reason);
  });

  it("speaks a new reading without its age, and not while there is no connection", async () => {
    holds(104, 7, GlucoseStatus.InRange);
    await render(CurrentGlucoseField);
    const status = page.getByRole("status");
    holds(112, 2, GlucoseStatus.InRange);
    await expect.element(status).toHaveTextContent("112 mg/dL, trend rising slowly, In range");

    store.connectionUnavailable = true;
    await expect.element(part("connection")).toBeVisible();
    await expect.element(status).toMatchTextContent(/^$/);
  });
});
