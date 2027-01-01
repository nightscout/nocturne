import type { Component } from "svelte";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { WidgetId } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => ({ current: undefined })),
}));
vi.mock("#lib/api/generated/batteries.generated.remote.js", () => ({
  getCurrentBatteryStatus: () => remoteQuery(() => undefined),
}));
vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () => remoteQuery(() => ({ features: { trackerPills: { enabled: false } } })),
}));
vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: vi.fn() }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));
vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

import { dashboardTopWidgets } from "#lib/stores/appearance-store.svelte.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { awaitFirstReads } from "#lib/test-stubs/test-realtime-store.js";
import CurrentBGDisplay from "./dashboard/CurrentBGDisplay.svelte";
import CurrentGlucoseWidget from "./dashboard/widgets/CurrentGlucoseWidget.svelte";
import MobileHeader from "./layout/MobileHeader.svelte";
import SidebarGlucoseWidget from "./layout/SidebarGlucoseWidget.svelte";
import CollapsedSidebarGlucoseWidget from "./layout/SidebarGlucoseWidgetCollapsedHarness.test.svelte";
import Harness from "./GlucoseSurfaceHarness.test.svelte";

const NOT_SHARED = "Not available with your access";

/** What a surface draws in place of the value while it waits. */
const waiting = () =>
  [...document.querySelectorAll('[data-slot="skeleton"], .ns-current-bg')].filter(
    (part) =>
      part.checkVisibility() &&
      (part.matches('[data-slot="skeleton"]') || part.textContent === "---")
  );

const SURFACES: [string, number, Component<never>, Record<string, unknown>?][] = [
  ["the header of a phone", 400, MobileHeader],
  ["the sidebar", 1280, SidebarGlucoseWidget],
  ["the collapsed sidebar", 1280, CollapsedSidebarGlucoseWidget],
  ["the Current glucose widget", 1280, CurrentGlucoseWidget],
  ["the dashboard header", 1280, CurrentBGDisplay],
  [
    "the dashboard header of the Nightscout theme",
    1280,
    CurrentBGDisplay,
    { layout: "nightscout" },
  ],
];

describe.each(SURFACES)("%s", (_, width, surface, given) => {
  const show = (prepare: (store: RealtimeStore) => void = () => {}) =>
    render(Harness, {
      props: { surface: surface as Component<Record<string, unknown>>, given, onstore: prepare },
    });

  beforeEach(async () => {
    await page.viewport(width, 900);
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
  });

  it("says that glucose is not shared, and does not wait for it", async () => {
    await show();

    await expect.element(page.getByText(NOT_SHARED).first()).toBeInTheDocument();
    await expect.element(page.getByText("—", { exact: true }).first()).toBeInTheDocument();
    expect(waiting()).toHaveLength(0);
  });

  it("waits for the first read, then says there is no reading", async () => {
    let store!: RealtimeStore;
    await show((made) => {
      store = made;
      awaitFirstReads(made);
    });

    await expect.poll(waiting).not.toHaveLength(0);
    expect(page.getByText(/No glucose reading|Not available/).elements()).toHaveLength(0);

    store.currentReadingLoaded = true;

    await expect.element(page.getByText("No glucose reading").first()).toBeInTheDocument();
    expect(waiting()).toHaveLength(0);
  });
});
