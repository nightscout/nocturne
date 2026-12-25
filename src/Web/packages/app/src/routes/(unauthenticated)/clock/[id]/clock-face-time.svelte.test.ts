import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/stores/public-clock-store.svelte.js", () => ({
  PublicClockStore: class {
    demoMode = false;
    alerts = [];
    missing = false;
    watchAlerts() {}
    watchFace() {}
    start() {}
    stop() {}
  },
}));
vi.mock("#lib/stores/realtime-store.svelte.js", async () => {
  const { getContext, setContext } = await import("svelte");
  return {
    setClockGlucoseSource: (source: unknown) => setContext("clock-glucose", source),
    getClockGlucoseSource: () => getContext("clock-glucose"),
  };
});
vi.mock("#lib/components/clock/ClockFaceRenderer.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/clock/ClockAlertBand.svelte", () => ({ default: () => {} }));
vi.mock("#lib/api/generated/clockFaces.generated.remote.js", () => ({
  getById: () =>
    remoteQuery(() => ({
      id: "f",
      config: { rows: [], settings: { alwaysShowTime: true, timeFormat: "24" } },
    })),
}));

import ClockFaceView from "./+page@.svelte";

describe("clock face view time", () => {
  beforeEach(() => {
    page.params.id = "11111111-1111-1111-1111-111111111111";
    page.data.effectivePermissions = ["glucose.read"];
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date(2026, 10, 30, 9, 59, 58));
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("moves the time on every second", async () => {
    await render(ClockFaceView);
    await expect.element(browserPage.getByText("09:59")).toBeVisible();

    await vi.advanceTimersByTimeAsync(1_000);
    await expect.element(browserPage.getByText("09:59")).toBeVisible();

    await vi.advanceTimersByTimeAsync(1_000);
    await expect.element(browserPage.getByText("10:00")).toBeVisible();
  });

  it("holds no timer once it is gone", async () => {
    const screen = await render(ClockFaceView);
    await expect.element(browserPage.getByText("09:59")).toBeVisible();
    expect(vi.getTimerCount()).toBeGreaterThan(0);

    await screen.unmount();

    expect(vi.getTimerCount()).toBe(0);
  });
});
