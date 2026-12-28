import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { reactiveFields } from "#lib/test-stubs/reactive-fields.svelte.js";

const NOW = Date.UTC(2026, 9, 25, 12, 0, 0);
const HOUR = 3600_000;
const store = reactiveFields({
  now: NOW,
  trackerDefinitions: [] as unknown[],
  trackerInstances: [] as unknown[],
  failedLists: [] as string[],
  awaitedLists: [] as string[],
  refused: false,
  readRefused: (list: string) => list === "trackers" && store.refused,
  readFailed: (...lists: string[]) => lists.some((list) => store.failedLists.includes(list)),
  awaitsFirstRead: (...lists: string[]) => lists.some((list) => store.awaitedLists.includes(list)),
});

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => store,
  tryGetRealtimeStore: () => store,
}));

import WidgetContainerHarness from "./WidgetContainerHarness.test.svelte";
import TrackersWidget from "./TrackersWidget.svelte";

const definition = (id: string, name: string) => ({ id, name, category: "Sensor" });
const instance = (id: string, definitionId: string, shownFrom: number | null) => ({
  id,
  definitionId,
  startedAt: new Date(NOW - 10 * HOUR).toISOString(),
  ageHours: 10,
  shownFrom: shownFrom === null ? undefined : new Date(shownFrom).toISOString(),
});

async function renderWidget() {
  await render(WidgetContainerHarness, { component: TrackersWidget, wide: false });
}

describe("TrackersWidget", () => {
  it("lists a tracker only once its show time has passed", async () => {
    store.now = NOW;
    store.trackerDefinitions = [definition("a", "Sensor"), definition("b", "Site")];
    store.trackerInstances = [instance("i-a", "a", NOW - HOUR), instance("i-b", "b", NOW + HOUR)];
    await renderWidget();

    await expect.element(page.getByText("Sensor")).toBeVisible();
    expect(page.getByText("Site").elements()).toHaveLength(0);

    store.now = NOW + HOUR;

    await expect.element(page.getByText("Site")).toBeVisible();
  });

  it("shows an error, not the empty state, when the first read of the trackers failed", async () => {
    store.trackerDefinitions = [];
    store.trackerInstances = [];
    store.failedLists = ["trackers"];
    await renderWidget();

    await expect
      .element(page.getByText("Could not load the trackers. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText("No active trackers").elements()).toHaveLength(0);
    store.failedLists = [];
  });

  it("says that the trackers it lists may not be all, until a read answers", async () => {
    store.now = NOW;
    store.trackerDefinitions = [definition("a", "Sensor")];
    store.trackerInstances = [instance("i-a", "a", NOW - HOUR)];
    store.failedLists = ["trackers"];
    await renderWidget();

    await expect.element(page.getByText("Sensor")).toBeVisible();
    await expect.element(page.getByText("Could not load all data.")).toBeVisible();

    store.failedLists = [];

    await vi.waitFor(() =>
      expect(page.getByText("Could not load all data.").elements()).toHaveLength(0)
    );
  });

  it("shows the empty state only once the first read lands with no tracker", async () => {
    store.trackerDefinitions = [];
    store.trackerInstances = [];
    store.awaitedLists = ["trackers"];
    await renderWidget();

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("No active trackers").elements()).toHaveLength(0);

    store.awaitedLists = [];

    await expect.element(page.getByText("No active trackers")).toBeVisible();
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("says the trackers are not available, not that there are none, when they are withheld", async () => {
    store.trackerDefinitions = [];
    store.trackerInstances = [];
    store.refused = true;
    await renderWidget();

    await expect.element(page.getByText("Not available with your access")).toBeVisible();
    expect(page.getByText("No active trackers").elements()).toHaveLength(0);
    store.refused = false;
  });

  it("shows the empty state when the trackers loaded with none", async () => {
    store.trackerDefinitions = [];
    store.trackerInstances = [];
    store.failedLists = [];
    await renderWidget();

    await expect.element(page.getByText("No active trackers")).toBeVisible();
    expect(
      page.getByText("Could not load the trackers. Reload the page to try again.").elements()
    ).toHaveLength(0);
  });

  it("does not list a tracker the server never shows at its visibility", async () => {
    store.now = NOW + 1000 * HOUR;
    store.trackerDefinitions = [definition("a", "Sensor")];
    store.trackerInstances = [instance("i-a", "a", null)];
    await renderWidget();

    await expect.element(page.getByText("No active trackers")).toBeVisible();
    expect(page.getByText("Sensor").elements()).toHaveLength(0);
  });

  it("draws a tracker that has reached no step in the neutral style", async () => {
    store.now = NOW;
    store.trackerDefinitions = [definition("a", "Sensor")];
    store.trackerInstances = [instance("i-a", "a", NOW - HOUR)];
    await renderWidget();

    const row = page.getByText("Sensor").element().closest("div.rounded");
    expect(row?.className).toContain("text-muted-foreground");
    expect(row?.className).not.toContain("severity");
  });
});
