import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { reactiveFields } from "#lib/test-stubs/reactive-fields.svelte.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { time } from "#lib/utils/formatting.js";

const store = reactiveFields({
  lastUpdated: null as number | null,
  glucoseRefused: false,
  readRefused: (list: string) => list === "glucose" && store.glucoseRefused,
});

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({ getRealtimeStore: () => store }));
vi.mock("#lib/api/generated/batteries.generated.remote.js", () => ({
  getCurrentBatteryStatus: () => remoteQuery(() => null),
}));

import LastUpdatedWidget from "./LastUpdatedWidget.svelte";

describe("LastUpdatedWidget", () => {
  beforeEach(() => {
    store.lastUpdated = null;
    store.glucoseRefused = false;
  });

  it("shows an unknown time, not the current one, with no reading", async () => {
    await render(LastUpdatedWidget);

    await expect.element(page.getByText("Unknown")).toBeVisible();
    await expect.element(page.getByText(time(null), { exact: true })).toBeVisible();
  });

  it("says the time is not available to a viewer who may not read the readings", async () => {
    store.glucoseRefused = true;
    await render(LastUpdatedWidget);

    await expect.element(page.getByText("Not available with your access")).toBeVisible();
    expect(page.getByText("Unknown").elements()).toHaveLength(0);
  });

  it("shows the time of the reading", async () => {
    store.lastUpdated = Date.now() - 5 * 60_000;
    await render(LastUpdatedWidget);

    await expect.element(page.getByText(time(store.lastUpdated), { exact: true })).toBeVisible();
    expect(page.getByText("Unknown").elements()).toHaveLength(0);
  });
});
