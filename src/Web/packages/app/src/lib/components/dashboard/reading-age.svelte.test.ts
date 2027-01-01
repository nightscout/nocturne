import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { reactiveFields } from "#lib/test-stubs/reactive-fields.svelte.js";
import { relativeAge } from "#lib/utils/formatting.js";
import { readServerClock } from "#lib/stores/server-clock.svelte.js";

const store = reactiveFields({
  currentBG: 123,
  currentEntry: { mills: 0, sgv: 123 },
  lastUpdated: 0,
  now: 0,
  direction: "Flat",
  currentReadingLoaded: true,
  connectionUnavailable: false,
  connectionPresentation: "live",
  connectionStats: { messageCount: 7, reconnectCount: 0 },
  trackerInstances: [],
  trackerDefinitions: [],
  legacyFallbacks: [],
  currentReservoir: null,
  readFailed: () => false,
  readRefused: () => false,
  awaitsFirstRead: () => false,
});

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => store,
  tryGetRealtimeStore: () => store,
}));
vi.mock("#lib/stores/status-pills.svelte.js", () => ({
  statusPills: () => ({ cob: null, basal: null, iob: null, loop: null, cobMissingSettings: [] }),
}));
vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () => remoteQuery(() => ({ features: { trackerPills: { enabled: false } } })),
}));
vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => ({})),
}));
vi.mock("#lib/api/generated/batteries.generated.remote.js", () => ({
  getCurrentBatteryStatus: () => remoteQuery(() => null),
}));

vi.mock("#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js", () => ({
  createChartDataEngine: () => ({}),
}));
vi.mock("#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import ConnectionStatus from "#lib/components/ConnectionStatus.svelte";
import CommandPaletteVitals from "#lib/components/command-palette/CommandPaletteVitals.svelte";
import MobileHeader from "#lib/components/layout/MobileHeaderHarness.test.svelte";
import SidebarGlucoseWidget from "#lib/components/layout/SidebarGlucoseWidget.svelte";
import { dashboardTopWidgets } from "#lib/stores/appearance-store.svelte.js";
import BGStatisticsCards from "./BGStatisticsCards.svelte";
import CurrentBGDisplay from "./current-bg-display-test-wrapper.svelte";
import CurrentGlucoseWidget from "./widgets/CurrentGlucoseWidget.svelte";
import LastUpdatedWidget from "./widgets/LastUpdatedWidget.svelte";

const MINUTE = 60_000;

function serverAhead(ms: number) {
  const asked = Date.now();
  readServerClock(asked + ms, asked);
}

const surfaces = {
  "the phone header": [400, () => render(MobileHeader)],
  "the dashboard tile": [1280, () => render(CurrentBGDisplay, { showPills: false })],
  "the glucose widget": [1280, () => render(CurrentGlucoseWidget)],
  "the sidebar": [1280, () => render(SidebarGlucoseWidget)],
  "the command palette": [1280, () => render(CommandPaletteVitals)],
  "the last update widget": [1280, () => render(LastUpdatedWidget)],
  "the statistics cards": [1280, () => render(BGStatisticsCards, { showWebSocketStatus: false })],
  "the connection status": [1280, () => render(ConnectionStatus)],
} as const;

describe("the age of the current reading on a device whose clock is wrong", () => {
  beforeEach(() => dashboardTopWidgets.hydrate([]));
  afterEach(() => serverAhead(0));

  const cases = Object.keys(surfaces).flatMap((name) =>
    [10, -15].map((ahead) => [name as keyof typeof surfaces, ahead] as const)
  );

  /** Shows a reading 7 minutes old by a server whose clock is `ahead` minutes ahead. */
  async function showSevenMinutesOld(ahead: number) {
    serverAhead(ahead * MINUTE);
    store.now = Date.now();
    store.lastUpdated = store.now + (ahead - 7) * MINUTE;
    store.currentEntry = { mills: store.lastUpdated, sgv: 123 };
  }

  it.each(cases)("is the server's on %s, %i minutes behind it", async (name, ahead) => {
    const [width, show] = surfaces[name];
    await page.viewport(width, 900);
    await showSevenMinutesOld(ahead);

    await show();

    const age = relativeAge(store.now - 7 * MINUTE, { now: store.now });
    await expect.element(page.getByText(age, { exact: false }).first()).toBeInTheDocument();
  });

  it("is the server's in the Nightscout layout", async () => {
    await page.viewport(1280, 900);
    await showSevenMinutesOld(10);

    await render(CurrentBGDisplay, { showPills: false, layout: "nightscout" });

    await expect.element(page.getByText("7 min ago")).toBeVisible();
  });
});
