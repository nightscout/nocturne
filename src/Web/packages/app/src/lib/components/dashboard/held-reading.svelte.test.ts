import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { reactiveFields } from "#lib/test-stubs/reactive-fields.svelte.js";

interface Reading {
  mills: number;
  sgv: number;
}

const store = reactiveFields({
  currentBG: 0,
  currentEntry: null as Reading | null,
  lastUpdated: null as number | null,
  now: 0,
  direction: "SingleUp",
  currentReadingLoaded: true,
  connectionUnavailable: false,
  trackerInstances: [],
  trackerDefinitions: [],
  legacyFallbacks: [],
  currentReservoir: null,
  readFailed: () => false,
  readRefused: () => false,
  awaitsFirstRead: () => false,
});
const summary = reactiveFields({
  current: undefined as (Reading & { status: GlucoseStatus; delta: number }) | undefined,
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
  getSummary: () => remoteQuery(() => ({ current: summary.current })),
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

import CommandPaletteVitals from "#lib/components/command-palette/CommandPaletteVitals.svelte";
import MobileHeader from "#lib/components/layout/MobileHeaderHarness.test.svelte";
import SidebarGlucoseWidget from "#lib/components/layout/SidebarGlucoseWidget.svelte";
import { dashboardTopWidgets } from "#lib/stores/appearance-store.svelte.js";
import CurrentBGDisplay from "./current-bg-display-test-wrapper.svelte";
import CurrentGlucoseWidget from "./widgets/CurrentGlucoseWidget.svelte";

const MINUTE = 60_000;

/** Shows a reading `minutes` old, and the server's status for it when `classified`. */
function show(sgv: number, minutes: number, classified: boolean) {
  const mills = store.now - minutes * MINUTE;
  store.currentBG = sgv;
  store.currentEntry = { mills, sgv };
  store.lastUpdated = mills;
  if (classified) summary.current = { mills, sgv, status: GlucoseStatus.InRange, delta: 5 };
}

interface Surface {
  width: number;
  show: () => unknown;
  /** Whether `value` is drawn as an old reading. */
  old: (value: Element) => boolean;
  /** The age as the surface writes it. */
  age: (minutes: number) => string;
  /** The sidebar gives no age with an old reading. */
  hidesOldAge?: boolean;
}

const ago = (minutes: number) => `${minutes}m ago`;
const muted = (value: Element) => value.closest(".bg-muted") !== null;

const surfaces: Record<string, Surface> = {
  "the phone header": { width: 400, show: () => render(MobileHeader), old: muted, age: ago },
  "the dashboard tile": {
    width: 1280,
    show: () => render(CurrentBGDisplay, { showPills: false }),
    old: muted,
    age: ago,
  },
  "the Nightscout layout": {
    width: 1280,
    show: () => render(CurrentBGDisplay, { showPills: false, layout: "nightscout" }),
    old: (value) => value.closest(".ns-stale") !== null,
    age: (minutes) => `${minutes} min ago`,
  },
  "the glucose widget": {
    width: 1280,
    show: () => render(CurrentGlucoseWidget),
    old: muted,
    age: ago,
  },
  "the sidebar": {
    width: 1280,
    show: () => render(SidebarGlucoseWidget),
    old: muted,
    age: ago,
    hidesOldAge: true,
  },
  "the command palette": {
    width: 1280,
    show: () => render(CommandPaletteVitals),
    old: (value) => getComputedStyle(value.parentElement!).opacity === "0.5",
    age: ago,
  },
};

describe.each(Object.entries(surfaces))(
  "%s, while it holds a reading for a newer one without a status",
  (_name, surface) => {
    const text = (content: string) => page.getByText(content, { exact: true }).first();
    // The tile holds the number with its trend, and what is spoken has commas.
    const value = (sgv: number) => page.getByText(new RegExp(`^${sgv}(?!.*,)`)).first();
    const arrows = () =>
      document.querySelectorAll("svg[class*=lucide-arrow]").length +
      (document.querySelector(".ns-direction")?.textContent?.trim() ? 1 : 0);

    beforeEach(async () => {
      await page.viewport(surface.width, 900);
      dashboardTopWidgets.hydrate([]);
      store.now = Date.now();
      summary.current = undefined;
    });

    it("shows an old one as old, with its own age, no arrow and no change", async () => {
      show(123, 14, true);
      await surface.show();
      await expect.poll(() => surface.old(value(123).element())).toBe(true);

      show(130, 5, false);

      await expect.element(value(130)).not.toBeInTheDocument();
      expect(surface.old(value(123).element())).toBe(true);
      expect(arrows()).toBe(0);
      expect(page.getByText("+5", { exact: true }).elements()).toHaveLength(0);
      expect(page.getByText(surface.age(5)).elements()).toHaveLength(0);
      if (!surface.hidesOldAge)
        await expect.element(page.getByText(surface.age(14)).first()).toBeVisible();
    });

    it("gives the age of the reading on screen, then that of the newer one with it", async () => {
      show(123, 8, true);
      await surface.show();
      await expect.element(text(surface.age(8))).toBeVisible();

      show(130, 2, false);

      await expect.element(value(123)).toBeVisible();
      await expect.element(text(surface.age(8))).toBeVisible();
      expect(page.getByText(surface.age(2)).elements()).toHaveLength(0);
      await expect.element(text("+5")).toBeVisible();

      show(130, 2, true);

      await expect.element(value(130)).toBeVisible();
      await expect.element(text(surface.age(2))).toBeVisible();
      expect(surface.old(value(130).element())).toBe(false);
    });
  }
);
