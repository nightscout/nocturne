import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { LegacyConsumableKind, RailItemId } from "@nocturne/api-client";

const { now, store, settings, pillsAt } = vi.hoisted(() => {
  const now = Date.UTC(2026, 5, 14, 9, 30, 0);
  return {
    now,
    store: {
      currentBG: 123,
      currentEntry: { mills: now, sgv: 123 },
      lastUpdated: now - 60_000,
      now,
      isConnected: true,
      isReady: true,
      entries: [{ mills: now, sgv: 123 }],
      direction: "Flat",
      demoMode: false,
      currentReservoir: 120 as number | null,
      currentLinkBatteryVoltage: null as number | null,
      reservoirMills: Date.now() as number | null,
      pumpValuesMills: Date.now() as number | null,
      sensorReadings: undefined as unknown,
      trackerInstances: [] as unknown[],
      trackerDefinitions: [] as unknown[],
      legacyFallbacks: [] as unknown[],
      refreshTrackers: () => Promise.resolve(),
      readFailed: () => false,
      readRefused: () => false,
    },
    settings: { features: { trackerPills: { enabled: true } } },
    /** The IOB pill at a time by the store's clock; none unless a test gives one. */
    pillsAt: { iob: (_at: number): { display: string } | null => null },
  };
});

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => store,
  tryGetRealtimeStore: () => store,
}));

vi.mock("#lib/stores/status-pills.svelte.js", () => ({
  statusPills: (_source: unknown, at: number) => ({
    cob: null,
    basal: null,
    iob: pillsAt.iob(at),
    loop: null,
    cobMissingSettings: [],
  }),
}));

vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () => remoteQuery(() => settings),
}));

import { dashboardRail, hiddenLegacyFallbacks } from "#lib/stores/appearance-store.svelte.js";
import CurrentBGDisplay from "#lib/components/dashboard/current-bg-display-test-wrapper.svelte";

const SENSOR_DEFINITION = {
  id: "def-1",
  name: "Sensor",
  category: "Sensor",
  dashboardVisibility: "Always",
  lifespanHours: 240,
};
const SENSOR_INSTANCE = {
  id: "inst-1",
  definitionId: "def-1",
  definitionName: "Sensor",
  category: "Sensor",
  startedAt: new Date(now - 48 * 3600_000).toISOString(),
  shownFrom: new Date(now - 48 * 3600_000).toISOString(),
  ageHours: 48,
  isActive: true,
};

const SITE_FALLBACK = {
  kind: "Site",
  latestEventAt: new Date(now - 50 * 3600_000).toISOString(),
  ageHours: 50,
  schedule: [],
  spec: { name: "Infusion Site", category: "Cannula", lifespanHours: 72 },
};

const DESKTOP = "status-pills";
const MOBILE = "status-pills-mobile";
// The pref writes through to localStorage, which every later test file's store reads at load.
const RAIL_STORAGE_KEY = "nocturne-dashboard-rail";
const HIDDEN_STORAGE_KEY = "nocturne-hidden-legacy-fallbacks";

const { Cob, Basal, Iob, Loop, Reservoir, LinkBattery, Trackers } = RailItemId;

/** The rail items a rail renders, in the order it renders them. */
function railItems(testId: string): string[] {
  const rail = page.getByTestId(testId).element();
  return [...rail.querySelectorAll("[data-rail-item]")].map(
    (item) => item.getAttribute("data-rail-item") ?? ""
  );
}

describe("StatusRail", () => {
  beforeEach(async () => {
    await page.viewport(1280, 900);
    dashboardRail.presentFrom({});
    settings.features.trackerPills.enabled = true;
    store.currentReservoir = 120;
    store.currentLinkBatteryVoltage = null;
    store.reservoirMills = Date.now();
    store.pumpValuesMills = Date.now();
    store.trackerDefinitions = [SENSOR_DEFINITION];
    store.trackerInstances = [SENSOR_INSTANCE];
    store.legacyFallbacks = [];
    hiddenLegacyFallbacks.presentFrom({});
  });

  afterEach(() => {
    dashboardRail.presentFrom({});
    localStorage.removeItem(RAIL_STORAGE_KEY);
    store.trackerInstances = [];
    store.trackerDefinitions = [];
    store.legacyFallbacks = [];
    pillsAt.iob = () => null;
    hiddenLegacyFallbacks.presentFrom({});
    localStorage.removeItem(HIDDEN_STORAGE_KEY);
  });

  /** The tracker pill buttons inside a rail, in the order they render. */
  function trackerPills(testId: string): string[] {
    const trackers = page
      .getByTestId(testId)
      .element()
      .querySelector(`[data-rail-item="${Trackers}"]`);
    return [...(trackers?.querySelectorAll("button") ?? [])].map(
      (button) => button.getAttribute("data-testid") ?? "tracker-pill"
    );
  }

  it("shows the sensor's own readings in the details of the sensor tracker", async () => {
    store.sensorReadings = {
      transmitterBatteryPercent: 71,
      transmitterBatteryMills: now,
      lifeLeftMinutes: 104 * 60,
      lifeLeftMills: now,
    };
    onTestFinished(() => void (store.sensorReadings = undefined));
    await render(CurrentBGDisplay);

    await page
      .getByTestId(DESKTOP)
      .getByRole("button", { name: /Sensor/ })
      .click();

    const details = page.getByTestId("tracker-pill-popover");
    await expect.element(details.getByText("Transmitter battery")).toBeVisible();
    await expect.element(details.getByText("4d 8h left")).toBeVisible();
  });

  it("shows a legacy age after the tracker pills, on desktop and mobile", async () => {
    store.legacyFallbacks = [SITE_FALLBACK];
    await render(CurrentBGDisplay);

    await expect
      .element(page.getByTestId(DESKTOP).getByRole("button", { name: /Infusion site/ }))
      .toBeVisible();
    expect(trackerPills(DESKTOP)).toEqual(["tracker-pill", "legacy-age-pill"]);

    await page.viewport(400, 900);
    await page.getByTestId(MOBILE).getByRole("button", { name: "Show all" }).click();
    await expect
      .element(page.getByTestId(MOBILE).getByRole("button", { name: /Infusion site/ }))
      .toBeVisible();
  });

  it("shows the trackers item for a legacy age alone", async () => {
    store.trackerInstances = [];
    store.legacyFallbacks = [SITE_FALLBACK];
    await render(CurrentBGDisplay);

    await expect
      .element(page.getByTestId(DESKTOP).getByRole("button", { name: /Infusion site/ }))
      .toBeVisible();
    expect(railItems(DESKTOP)).toContain(Trackers);
  });

  it("does not show a legacy age the user hid", async () => {
    store.legacyFallbacks = [SITE_FALLBACK];
    hiddenLegacyFallbacks.hydrate([LegacyConsumableKind.Site]);
    await render(CurrentBGDisplay);

    await expect
      .element(page.getByTestId(DESKTOP).getByRole("button", { name: /Sensor/ }))
      .toBeVisible();
    expect(page.getByRole("button", { name: /Infusion site/ }).elements()).toHaveLength(0);
  });

  it("shows the ordered items first and the rest after them in default order", async () => {
    dashboardRail.hydrate({ order: [Reservoir, Iob] });
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP).getByText("Reservoir")).toBeVisible();
    expect(railItems(DESKTOP)).toEqual([Reservoir, Iob, Cob, Basal, Loop, Trackers]);
  });

  it("does not show an item the user hid", async () => {
    dashboardRail.hydrate({ hidden: [Basal, Loop, Trackers] });
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP).getByText("COB")).toBeVisible();
    expect(railItems(DESKTOP)).toEqual([Cob, Iob, Reservoir]);
    expect(page.getByRole("button", { name: /Sensor/ }).elements()).toHaveLength(0);
  });

  it("shows every item, trackers included, for the default preference", async () => {
    await render(CurrentBGDisplay);

    await expect
      .element(page.getByTestId(DESKTOP).getByRole("button", { name: /Sensor/ }))
      .toBeVisible();
    expect(railItems(DESKTOP)).toEqual([Cob, Basal, Iob, Loop, Reservoir, Trackers]);
  });

  it("hides trackers while the tenant turns tracker pills off, even where the user placed them", async () => {
    settings.features.trackerPills.enabled = false;
    dashboardRail.hydrate({ order: [Trackers, Cob] });
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP).getByText("COB")).toBeVisible();
    expect(railItems(DESKTOP)).toEqual([Cob, Basal, Iob, Loop, Reservoir]);
    expect(page.getByRole("button", { name: /Sensor/ }).elements()).toHaveLength(0);
  });

  it("keeps the reservoir out while the pump reports none", async () => {
    store.currentReservoir = null;
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP).getByText("COB")).toBeVisible();
    expect(railItems(DESKTOP)).not.toContain(Reservoir);
  });

  it("shows an empty reservoir as 0", async () => {
    store.currentReservoir = 0;
    await render(CurrentBGDisplay);

    await expect
      .element(page.getByTestId(DESKTOP).getByText("0.0 U", { exact: true }))
      .toBeVisible();
  });

  it("shows the IOB that holds at the time of the store's clock", async () => {
    pillsAt.iob = (at) => (at === now ? { display: "1.50U" } : null);
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP).getByText("1.50U")).toBeVisible();
  });

  it("shows the link battery after the reservoir once a voltage is reported", async () => {
    store.currentLinkBatteryVoltage = 2.93;
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP).getByText("2.93 V")).toBeVisible();
    expect(railItems(DESKTOP)).toEqual([Cob, Basal, Iob, Loop, Reservoir, LinkBattery, Trackers]);
  });

  it("dates the reservoir and the link battery each by its own time when the pump went silent", async () => {
    store.currentLinkBatteryVoltage = 2.93;
    store.reservoirMills = Date.now() - 3 * 3600_000;
    store.pumpValuesMills = Date.now() - 5 * 3600_000;
    await render(CurrentBGDisplay);

    const desktop = page.getByTestId(DESKTOP);
    await expect.element(desktop.getByText("120.0 U · 3h ago")).toBeVisible();
    await expect.element(desktop.getByText("2.93 V · 5h ago")).toBeVisible();
  });

  it("shows the same rail, trackers included, in the mobile layout", async () => {
    await page.viewport(400, 900);
    dashboardRail.hydrate({ order: [Trackers, Loop, Cob], hidden: [Basal, Iob, Reservoir] });
    await render(CurrentBGDisplay);

    const mobile = page.getByTestId(MOBILE);
    await expect.element(mobile.getByRole("button", { name: /Sensor/ })).toBeVisible();
    await expect.element(page.getByTestId(DESKTOP)).not.toBeVisible();
    expect(railItems(MOBILE)).toEqual([Trackers, Loop, Cob]);
  });

  it("leaves out the mobile rail while none of its items has anything to show", async () => {
    await page.viewport(400, 900);
    store.trackerInstances = [];
    store.currentReservoir = null;
    dashboardRail.hydrate({ hidden: [Cob, Basal, Iob, Loop] });
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP)).toBeInTheDocument();
    expect(page.getByTestId(MOBILE).elements()).toHaveLength(0);
  });

  it("shows the first four items on a phone and the rest after Show all", async () => {
    await page.viewport(400, 900);
    await render(CurrentBGDisplay);

    const mobile = page.getByTestId(MOBILE);
    const toggle = mobile.getByRole("button", { name: "Show all" });
    await expect.element(mobile.getByText("COB")).toBeVisible();
    await expect.element(toggle).toHaveAttribute("aria-expanded", "false");
    await expect.element(mobile.getByText("Reservoir level")).not.toBeVisible();
    expect(mobile.getByRole("button", { name: /Sensor/ }).elements()).toHaveLength(0);

    await toggle.click();

    await expect.element(mobile.getByText("Reservoir level")).toBeVisible();
    await expect.element(mobile.getByRole("button", { name: /Sensor/ })).toBeVisible();
    await expect
      .element(mobile.getByRole("button", { name: "Show fewer" }))
      .toHaveAttribute("aria-expanded", "true");
    expect(railItems(MOBILE)).toEqual([Cob, Basal, Iob, Loop, Reservoir, Trackers]);
  });

  it("shows trackers in front on a phone while one gives a warning", async () => {
    await page.viewport(400, 900);
    store.trackerInstances = [
      {
        ...SENSOR_INSTANCE,
        schedule: [{ urgency: "Warn", firesAt: new Date(now - 3600_000).toISOString() }],
      },
    ];
    await render(CurrentBGDisplay);

    const mobile = page.getByTestId(MOBILE);
    await expect.element(mobile.getByRole("button", { name: /Sensor/ })).toBeVisible();
    await expect.element(mobile.getByText("Reservoir level")).not.toBeVisible();
  });

  it("shows trackers in front on a phone while a legacy age is past its warning", async () => {
    await page.viewport(400, 900);
    store.legacyFallbacks = [
      {
        ...SITE_FALLBACK,
        schedule: [{ urgency: "Warn", firesAt: new Date(now - 3600_000).toISOString() }],
      },
    ];
    await render(CurrentBGDisplay);

    const mobile = page.getByTestId(MOBILE);
    await expect.element(mobile.getByRole("button", { name: /Infusion site/ })).toBeVisible();
    await expect.element(mobile.getByText("Reservoir level")).not.toBeVisible();
  });

  it("shows every desktop item without a Show all button", async () => {
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP).getByText("Reservoir level")).toBeVisible();
    expect(
      page.getByTestId(DESKTOP).getByRole("button", { name: "Show all" }).elements()
    ).toHaveLength(0);
  });

  it("hides the mobile layout at desktop width", async () => {
    await render(CurrentBGDisplay);

    await expect.element(page.getByTestId(DESKTOP)).toBeVisible();
    await expect.element(page.getByTestId(MOBILE)).not.toBeVisible();
  });
});
