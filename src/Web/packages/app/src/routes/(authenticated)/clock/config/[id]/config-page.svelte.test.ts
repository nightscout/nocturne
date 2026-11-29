import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";

const mocks = vi.hoisted(() => ({ refreshFaces: vi.fn(), refreshPreview: vi.fn() }));

vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getDefinitions: () => remoteQuery(() => []),
}));
vi.mock("#lib/api/clockfaces.remote.js", () => ({
  getByIdForEdit: () =>
    remoteQuery(() => ({
      name: "Bedside",
      config: {
        rows: [{ elements: [{ id: "iob-1", type: "iob" }, { id: "time-1", type: "time" }] }],
        settings: { timeFormat: "24" },
      },
    })),
}));
vi.mock("#lib/api/generated/clockFaces.generated.remote.js", () => ({
  list: () => Object.assign(remoteQuery(() => []), { refresh: mocks.refreshFaces }),
  getStarter: () => remoteQuery(() => ({ rows: [], settings: {} })),
  update: vi.fn(),
}));
vi.mock("#lib/api/generated/clockFaceDatas.generated.remote.js", () => ({
  getClockFaceParts: () => remoteQuery(() => undefined),
  previewClockFaceData: () => Object.assign(remoteQuery(() => ({})), { refresh: mocks.refreshPreview }),
}));
vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => ({}),
  clockGlucoseSourceOf: () => ({ currentBG: null }),
}));
vi.mock("#lib/components/dashboard/glucose-chart/GlucoseChartCard.svelte", () => ({ default: () => {} }));

import ConfigPage from "./+page.svelte";

async function renderLoaded() {
  const screen = render(ConfigPage);
  await expect.element(browserPage.getByPlaceholder("Clock name")).toHaveValue("Bedside");
  return screen;
}

describe("clock builder page refreshing what a face shows", () => {
  beforeEach(() => {
    page.params = { id: "face-1" };
    mocks.refreshFaces.mockReset();
    mocks.refreshFaces.mockResolvedValue(undefined);
    mocks.refreshPreview.mockReset();
    mocks.refreshPreview.mockResolvedValue(undefined);
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date(2026, 10, 30, 9, 59, 58));
  });

  afterEach(() => {
    vi.useRealTimers();
    setTabHidden(false);
  });

  it("reads the screen status and the preview data every minute while the tab is visible", async () => {
    await renderLoaded();

    await vi.advanceTimersByTimeAsync(59_000);
    expect(mocks.refreshFaces).not.toHaveBeenCalled();
    expect(mocks.refreshPreview).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1_000);

    expect(mocks.refreshFaces).toHaveBeenCalledOnce();
    expect(mocks.refreshPreview).toHaveBeenCalledOnce();
  });

  it("stops reading both while the tab is hidden, and reads both as soon as it is shown", async () => {
    await renderLoaded();

    changeTabVisibility(true);
    await vi.advanceTimersByTimeAsync(180_000);
    expect(mocks.refreshFaces).not.toHaveBeenCalled();
    expect(mocks.refreshPreview).not.toHaveBeenCalled();

    changeTabVisibility(false);
    expect(mocks.refreshFaces).toHaveBeenCalledOnce();
    expect(mocks.refreshPreview).toHaveBeenCalledOnce();
  });

  it("stops reading both once the page is gone", async () => {
    const screen = await renderLoaded();

    await screen.unmount();
    await vi.advanceTimersByTimeAsync(180_000);

    expect(mocks.refreshFaces).not.toHaveBeenCalled();
    expect(mocks.refreshPreview).not.toHaveBeenCalled();
  });

  it("moves the preview's clock on every second", async () => {
    await renderLoaded();
    await expect.element(browserPage.getByText("09:59")).toBeVisible();

    await vi.advanceTimersByTimeAsync(2_000);

    await expect.element(browserPage.getByText("10:00")).toBeVisible();
  });
});
