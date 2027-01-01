import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { WidgetId } from "@nocturne/api-client";
import { dashboardTopWidgets } from "#lib/stores/appearance-store.svelte.js";
import { GlucoseStatus } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { resetWatercolour } from "#lib/test-stubs/watercolour-deferral.svelte.js";

const { now, store, settings } = vi.hoisted(() => {
  const now = Date.UTC(2026, 5, 14, 9, 30, 0);
  return {
    now,
    store: {
      currentBG: 123,
      currentEntry: { mills: now, sgv: 123 } as {
        mills: number;
        sgv: number;
        outsideSensorRange?: string;
      },
      lastUpdated: now as number | null,
      now,
      isConnected: true,
      connectionUnavailable: false,
      entries: [{ mills: now, sgv: 123 }],
      currentReadingLoaded: true,
      direction: "Flat",
      demoMode: false,
      trackerInstances: [] as unknown[],
      trackerDefinitions: [] as unknown[],
      legacyFallbacks: [] as unknown[],
      timeSinceReading: Symbol("derived sentinel"),
      noteTreatmentWrite: () => {},
      glucoseFailed: false,
      glucoseRefused: false,
      readFailed(...lists: string[]) {
        return this.glucoseFailed && lists.includes("glucose");
      },
      readRefused(list: string) {
        return this.glucoseRefused && list === "glucose";
      },
      awaitsFirstRead() {
        return !this.glucoseRefused && !this.currentReadingLoaded;
      },
    },
    settings: { features: { trackerPills: { enabled: false } } },
  };
});

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => store,
  tryGetRealtimeStore: () => store,
}));

vi.mock("#lib/stores/status-pills.svelte.js", () => ({
  statusPills: () => ({ cob: null, basal: null, iob: null, loop: null, cobMissingSettings: [] }),
}));

vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () => remoteQuery(() => settings),
}));

const summary = vi.hoisted(() => ({
  current: undefined as { mills: number; sgv: number; status: string; delta?: number } | undefined,
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => ({ current: summary.current })),
}));

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

vi.mock("water-ui", async (importOriginal) => {
  const fake = await import("#lib/test-stubs/Watercolour.test-stub.svelte");
  return {
    ...(await importOriginal<typeof import("water-ui")>()),
    Artwork: fake.default,
    mountPlayer: fake.mountPlayer,
    bloomScene: fake.bloomScene,
  };
});

// The value indicator uses Tooltip.Root, whose provider Sidebar.Provider supplies in the
// app layout; the wrapper stands in for it.
import CurrentBGDisplay from "./current-bg-display-test-wrapper.svelte";

describe("CurrentBGDisplay", () => {
  afterEach(() => {
    store.trackerInstances = [];
    store.trackerDefinitions = [];
    store.currentBG = 123;
    store.currentEntry = { mills: now, sgv: 123 };
    store.lastUpdated = now;
    store.connectionUnavailable = false;
    store.glucoseFailed = false;
    settings.features.trackerPills.enabled = false;
    summary.current = undefined;
    resetWatercolour();
  });

  it("lays the wash's still over the reading on screen at once, with no bloom", async () => {
    resetWatercolour();
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    summary.current = { mills: now, sgv: 123, status: GlucoseStatus.High };
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByTestId("artwork-wash")).toBeInTheDocument();
    expect(page.getByTestId("glucose-tile-bloom").elements()).toHaveLength(0);
  });

  it.each([
    ["current", 0, 1],
    ["stale", 60, 0],
  ])("shows the change of a %s reading only while it is current", async (_name, age, shown) => {
    await page.viewport(1280, 900);
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    summary.current = { mills: now, sgv: 123, status: GlucoseStatus.InRange, delta: 5 };
    store.lastUpdated = now - age * 60_000;
    try {
      await render(CurrentBGDisplay, { showPills: false });

      await expect.element(page.getByText("123", { exact: true })).toBeVisible();
      expect(page.getByText("+5", { exact: true }).elements()).toHaveLength(shown);
    } finally {
      store.lastUpdated = now;
    }
  });

  it("renders status text without reading a Symbol timeSinceReading value", () => {
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    expect(() => render(CurrentBGDisplay, { showPills: false })).not.toThrow();
  });

  it.each([
    [GlucoseStatus.UrgentLow, "Very low"],
    [GlucoseStatus.Low, "Low"],
    [GlucoseStatus.InRange, "In range"],
    [GlucoseStatus.High, "High"],
    [GlucoseStatus.UrgentHigh, "Very high"],
  ])(
    "speaks the reading, its direction and its %s range, and shows no range text",
    async (status, label) => {
      await page.viewport(1280, 900);
      dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
      summary.current = { mills: now, sgv: 123, status };
      await render(CurrentBGDisplay, { showPills: false });

      await expect
        .element(page.getByRole("status"))
        .toMatchTextContent(`123 mg/dL, trend stable, ${label}`);
      await expect.element(page.getByText("123", { exact: true })).toBeVisible();
      expect(page.getByText(label, { exact: true }).elements()).toHaveLength(0);
    }
  );

  it.each([
    ["Below", 39, "LOW"],
    ["Above", 401, "HIGH"],
  ])(
    "shows a reading %s the range of the sensor as the word, not the number",
    async (outsideSensorRange, sgv, word) => {
      await page.viewport(1280, 900);
      dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
      store.currentBG = sgv;
      store.currentEntry = { mills: now, sgv, outsideSensorRange };
      await render(CurrentBGDisplay, { showPills: false });

      await expect.element(page.getByText(word, { exact: true })).toBeVisible();
      expect(page.getByText(String(sgv)).elements()).toHaveLength(0);
    }
  );

  it("shows a stale reading with no range color, and does not speak it", async () => {
    await page.viewport(1280, 900);
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    summary.current = { mills: now, sgv: 123, status: GlucoseStatus.High };
    store.lastUpdated = now - 13 * 60_000;
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("13m ago")).toBeVisible();
    await expect.element(page.getByText("123", { exact: true })).toHaveClass("bg-muted");
    await expect.element(page.getByRole("status")).toMatchTextContent("");
  });

  it("says that the connection is lost, in place of the age of the reading", async () => {
    await page.viewport(1280, 900);
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    store.connectionUnavailable = true;
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("Connection error")).toBeVisible();
  });

  it("gives no age when there is no reading", async () => {
    await page.viewport(1280, 900);
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    store.currentBG = 0;
    store.currentEntry = null as never;
    store.lastUpdated = null;
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("Unknown", { exact: true })).toBeVisible();
    expect(page.getByText("now", { exact: true }).elements()).toHaveLength(0);
  });

  it("shows the reading a document came with, and speaks none until the page has read it", async () => {
    await page.viewport(1280, 900);
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    summary.current = { mills: now, sgv: 123, status: GlucoseStatus.InRange };
    store.currentReadingLoaded = false;
    try {
      await render(CurrentBGDisplay, { showPills: false });

      await expect.element(page.getByText("123", { exact: true })).toBeVisible();
      await expect.element(page.getByRole("status")).toMatchTextContent("");
    } finally {
      store.currentReadingLoaded = true;
    }
  });

  it("speaks nothing while the server has not classified the reading", async () => {
    await page.viewport(1280, 900);
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("123", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("status")).toMatchTextContent("");
    expect(page.getByText("In range").elements()).toHaveLength(0);
  });

  it("keeps the reading in the header while the Current glucose widget is not showing", async () => {
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("123", { exact: true })).toBeInTheDocument();
  });

  it("shows no reading, not 0, when the newest reading has no value", async () => {
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    store.currentBG = 0;
    store.currentEntry = { mills: now, sgv: 0 };
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("No glucose reading")).toBeInTheDocument();
    await expect.element(page.getByText("—", { exact: true })).toBeInTheDocument();
    expect(page.getByText("0", { exact: true }).elements()).toHaveLength(0);
  });

  it("says the readings did not load, not that there is no reading, when their read failed", async () => {
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    store.currentBG = 0;
    store.currentEntry = null as never;
    store.glucoseFailed = true;
    await render(CurrentBGDisplay, { showPills: false });

    await expect
      .element(page.getByText("Could not load the glucose readings."))
      .toBeInTheDocument();
    expect(page.getByText("No glucose reading").elements()).toHaveLength(0);
  });

  it("hands the reading to the Current glucose widget when the grid shows it", async () => {
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd, WidgetId.BgDelta]);
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("123", { exact: true })).not.toBeInTheDocument();
  });

  it("keeps the reading when the widget is stored past the grid's last slot", async () => {
    dashboardTopWidgets.hydrate([
      WidgetId.TirChart,
      WidgetId.Tdd,
      WidgetId.Clock,
      WidgetId.BgDelta,
    ]);
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("123", { exact: true })).toBeInTheDocument();
  });

  it("hides the tracker pills while the tenant's settings turn them off", async () => {
    await page.viewport(1280, 900);
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd]);
    settings.features.trackerPills.enabled = false;
    store.trackerDefinitions = [
      {
        id: "def-1",
        name: "Sensor",
        category: "Sensor",
        dashboardVisibility: "Always",
        lifespanHours: 240,
      },
    ];
    store.trackerInstances = [
      {
        id: "inst-1",
        definitionId: "def-1",
        definitionName: "Sensor",
        category: "Sensor",
        startedAt: new Date(now - 48 * 3600_000).toISOString(),
        shownFrom: new Date(now - 48 * 3600_000).toISOString(),
        ageHours: 48,
        isActive: true,
      },
    ];
    await render(CurrentBGDisplay, { showPills: false });

    await expect.element(page.getByText("123", { exact: true })).toBeVisible();
    expect(page.getByRole("button", { name: /Sensor/ }).elements()).toHaveLength(0);
  });

  it("loads the tracker completion dialog when a tracker pill is first completed", async () => {
    // The pills are hidden below the container's @md width.
    await page.viewport(1280, 900);
    settings.features.trackerPills.enabled = true;
    store.trackerDefinitions = [
      {
        id: "def-1",
        name: "Sensor",
        category: "Sensor",
        dashboardVisibility: "Always",
        lifespanHours: 240,
      },
    ];
    store.trackerInstances = [
      {
        id: "inst-1",
        definitionId: "def-1",
        definitionName: "Sensor",
        category: "Sensor",
        startedAt: new Date(now - 48 * 3600_000).toISOString(),
        shownFrom: new Date(now - 48 * 3600_000).toISOString(),
        ageHours: 48,
        isActive: true,
      },
    ];
    await render(CurrentBGDisplay, { showPills: false });

    const dialog = page.getByTestId("tracker-completion-dialog");
    expect(dialog.elements()).toHaveLength(0);

    await page.getByRole("button", { name: /Sensor/ }).click();
    await page.getByRole("button", { name: "Complete tracker" }).click();

    await expect.element(dialog).toBeVisible();
    await expect.element(dialog.getByText("Complete Sensor")).toBeVisible();
  });
});
