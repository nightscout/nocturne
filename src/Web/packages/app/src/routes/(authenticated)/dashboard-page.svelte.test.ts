import { render } from "vitest-browser-svelte";
import type { ComponentProps } from "svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import {
  WidgetId,
  WidgetPlacement,
  type FeatureSettings,
  type WidgetConfig,
} from "@nocturne/api-client";
import { dashboardTopWidgets } from "#lib/stores/appearance-store.svelte.js";
import { transformChartData } from "@nocturne/charts/core";

// The dashboard's own sections are stood down to markers, one testid each: what
// is under test is which of them the page renders, not what any of them shows.
vi.mock("#lib/components/dashboard/index.js", async () => ({
  CurrentBGDisplay: (await import("#lib/test-stubs/CurrentBgDisplay.test-stub.svelte")).default,
  GlucoseChartCard: (await import("#lib/test-stubs/GlucoseChartCard.test-stub.svelte")).default,
  RecentEntriesCard: (await import("#lib/test-stubs/RecentEntriesCard.test-stub.svelte")).default,
  RecentTreatmentsCard: (await import("#lib/test-stubs/RecentTreatmentsCard.test-stub.svelte"))
    .default,
  WidgetGrid: (await import("#lib/test-stubs/WidgetGrid.test-stub.svelte")).default,
}));

const uiSettings = vi.hoisted(() => ({
  features: {} as FeatureSettings,
  predictionEnabled: undefined as boolean | undefined,
}));

vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () =>
    remoteQuery(() => ({
      features: uiSettings.features,
      algorithm: { prediction: { enabled: uiSettings.predictionEnabled } },
    })),
}));

const setupHub = vi.hoisted(() => ({ showStrip: false }));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () =>
    remoteQuery(() => ({
      ...setupHub,
      revision: "r1",
      resolvedCount: 3,
      totalCount: 5,
      items: [],
    })),
  dismissSetupStrip: vi.fn(),
}));

vi.mock("#lib/api/generated/connectorStatus.generated.remote.js", () => ({
  getStatus: () => remoteQuery(() => []),
}));

import { page as appPage } from "$app/state";
import { openDocument } from "#lib/test-utils/document-pulse.js";
import { ARRIVAL_LIMIT_MS } from "#lib/utils/served-with-document.js";
import DashboardPageHarness from "./DashboardPageHarness.test.svelte";

type HarnessProps = ComponentProps<typeof DashboardPageHarness>;

const PINNED = [WidgetId.BgDelta, WidgetId.TirChart, WidgetId.Tdd];

function features(...widgets: WidgetConfig[]): FeatureSettings {
  return { widgets };
}

function mainSection(id: WidgetId, enabled: boolean): WidgetConfig {
  return { id, enabled, placement: WidgetPlacement.Main };
}

// A reading on hand takes the page down its "this instance has data" path, so
// the chart area renders its chart rather than the first-reading check.
const pageData: HarnessProps["data"] = {
  tenantless: false,
  opening: null,
  reportTimeZone: null,
  dataSourceLabels: [],
  regionEnergyUnits: null,
  isAuthenticated: true,
  hasAccount: true,
  isShareHost: false,
  isWrappedHost: false,
  canViewRealtimeData: false,
  showBackupSignInPrompt: false,
  showRecoveryEmailPrompt: false,
  recoveryEmailHasAddress: false,
  relayNotice: { show: false },
  relayAlertStatus: { show: false },
  tenantTargets: [],
  isDemo: false,
  isGuestSession: false,
  isPlatformAdmin: false,
  isPlatformAccessGrant: false,
  isHandedOffSession: false,
  tenantSlug: "sleepy",
  baseDomain: null,
  guestExpiresAt: null,
  nextResetAt: null,
  nextVisitorResetAt: null,
  demoKind: null,
  lastSignIn: null,
  identityOffer: null,
  dashboardSlugs: [],
  effectivePermissions: ["*"],
  limitTo24Hours: false,
  refusedAsDemoSubject: false,
  refusedStaffWritesAsDemoSubject: false,
  demoPersona: null,
  onboardingComplete: true,
  pillRows: { desktop: 1, mobile: 1 },
  sidebarOpen: true,
  displayPreferences: [],
  displayLanguage: "en",
  serverPreferences: null,
  tenantPreferences: null,
  user: {
    subjectId: "subject-1",
    name: "Test User",
    roles: [],
    permissions: [],
  },
  initialChartData: {
    ...transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: [{ time: Date.now(), sgv: 120 }],
    }),
    readAt: 0,
  },
  plotSnapshot: null,
  wideWindow: false,
  initialUiSettings: null,
  initialPredictionsAvailable: null,
  firstReading: null,
  firstSummary: null,
  statistics: null,
  streamedChartData: null,
  pulse: null,
  servedAt: null,
  PeoplePage: null,
};

const noGlucose: HarnessProps["data"] = {
  ...pageData,
  canViewRealtimeData: true,
  initialChartData: {
    ...transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: [],
    }),
    readAt: 0,
  },
};

const grid = () => page.getByTestId("widget-grid");
const glucoseChart = () => page.getByTestId("glucose-chart");
const recentEntries = () => page.getByTestId("recent-entries");
const recentTreatments = () => page.getByTestId("recent-treatments");

async function renderDashboard(
  settings: FeatureSettings,
  {
    data = pageData,
    withRealtimeStore = false,
    currentReadingLoaded = false,
    glucoseFailed = false,
  }: {
    data?: HarnessProps["data"];
    withRealtimeStore?: boolean;
    currentReadingLoaded?: boolean;
    glucoseFailed?: boolean;
  } = {}
) {
  uiSettings.features = settings;
  await render(DashboardPageHarness, {
    props: { data, withRealtimeStore, currentReadingLoaded, glucoseFailed },
  });
}

describe("dashboard page", () => {
  beforeEach(() => {
    dashboardTopWidgets.hydrate(PINNED);
    uiSettings.predictionEnabled = undefined;
    setupHub.showStrip = false;
    appPage.data = {};
  });

  it.each([390, 1280])("puts what is still to set up above the chart at %i px", async (width) => {
    await page.viewport(width, 900);
    setupHub.showStrip = true;
    appPage.data = { effectivePermissions: ["*"] };
    await renderDashboard(features());
    const strip = page.getByTestId("setup-strip");
    await expect.element(strip).toBeVisible();
    await expect.element(glucoseChart()).toBeVisible();

    const top = (element: Element) => element.getBoundingClientRect().top;
    expect(top(strip.element())).toBeLessThan(top(glucoseChart().element()));
    await strip.getByRole("button", { name: "Dismiss setup reminder" }).click();
    await expect.element(strip).not.toBeInTheDocument();
  });

  it("keeps the user's top widgets when the tenant turns the Statistics section off", async () => {
    await renderDashboard(features(mainSection(WidgetId.Statistics, false)));

    await expect.element(grid()).toBeVisible();
    await expect.element(grid()).toMatchTextContent(PINNED.join(","));
  });

  it("renders the top grid from the per-user list, not from tenant settings", async () => {
    dashboardTopWidgets.hydrate([WidgetId.Clock]);

    await renderDashboard(
      features(
        mainSection(WidgetId.Statistics, false),
        mainSection(WidgetId.DailyStats, false),
        mainSection(WidgetId.Treatments, false)
      )
    );

    await expect.element(grid()).toMatchTextContent(WidgetId.Clock);
  });

  it("renders every main section the tenant leaves on", async () => {
    await renderDashboard(features());

    await expect.element(glucoseChart()).toBeVisible();
    await expect.element(recentEntries()).toBeVisible();
    await expect.element(recentTreatments()).toBeVisible();
  });

  // The counterpart to the two above: the gates that own a section still hide
  // it, so moving the grid out of one of them did not loosen the rest.
  it("still hides each main section its own row disables", async () => {
    await renderDashboard(
      features(
        mainSection(WidgetId.GlucoseChart, false),
        mainSection(WidgetId.DailyStats, false),
        mainSection(WidgetId.Treatments, false)
      )
    );

    await expect.element(grid()).toBeVisible();
    await expect.element(glucoseChart()).not.toBeInTheDocument();
    await expect.element(recentEntries()).not.toBeInTheDocument();
    await expect.element(recentTreatments()).not.toBeInTheDocument();
  });

  it("holds the chart's plot while a realtime viewer's starting data loads", async () => {
    await renderDashboard(features(), {
      data: { ...pageData, canViewRealtimeData: true },
      withRealtimeStore: true,
    });

    await expect.element(glucoseChart()).toHaveAttribute("data-defer-drawing", "true");
  });

  it("draws the chart's plot once the current reading has landed, ahead of the rest of the starting data", async () => {
    await renderDashboard(features(), {
      data: { ...pageData, canViewRealtimeData: true },
      withRealtimeStore: true,
      currentReadingLoaded: true,
    });

    await expect.element(glucoseChart()).toHaveAttribute("data-defer-drawing", "false");
  });

  it("hands the chart the data that arrives behind the page", async () => {
    let arrive: (data: typeof pageData.initialChartData) => void = () => {};
    const streamedChartData = new Promise<typeof pageData.initialChartData>(
      (resolve) => (arrive = resolve)
    );
    await renderDashboard({}, { data: { ...pageData, initialChartData: null, streamedChartData } });
    await expect.element(glucoseChart()).toHaveAttribute("data-pending", "true");

    arrive(pageData.initialChartData);

    await expect.element(glucoseChart()).toHaveAttribute("data-readings", "1");
    await expect.element(glucoseChart()).toHaveAttribute("data-pending", "false");
  });

  it("waits for the chart's data as long as the server says that it still reads it", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      const { pulse, outlastLimit } = openDocument();
      const streamedChartData = new Promise<never>(() => {});
      await renderDashboard(
        {},
        { data: { ...pageData, initialChartData: null, streamedChartData, pulse } }
      );
      await outlastLimit();
      expect(glucoseChart().element().getAttribute("data-pending")).toBe("true");

      await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS);
      expect(glucoseChart().element().getAttribute("data-pending")).toBe("false");
    } finally {
      vi.useRealTimers();
    }
  });

  it("shows the first-reading empty state when the readings loaded with none", async () => {
    await renderDashboard(features(), {
      data: noGlucose,
      withRealtimeStore: true,
      currentReadingLoaded: true,
    });

    await expect.element(page.getByTestId("first-reading-empty-state")).toBeVisible();
  });

  it("shows a viewer who may not read glucose the chart, and claims no first reading", async () => {
    // Loaded ahead, so the empty state would mount within the wait below if the check resolved.
    await import("#lib/components/dashboard/first-reading/FirstReadingEmptyState.svelte");
    await renderDashboard(features(), {
      data: { ...noGlucose, isShareHost: true, effectivePermissions: ["treatments.read"] },
      withRealtimeStore: true,
      currentReadingLoaded: true,
    });

    await expect.element(glucoseChart()).toBeVisible();
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(page.getByTestId("first-reading-empty-state").elements()).toHaveLength(0);
    await expect.element(glucoseChart()).toBeVisible();
  });

  it("leaves the chart out for a viewer the chart data is refused to", async () => {
    await renderDashboard(features(), {
      data: { ...noGlucose, isShareHost: true, effectivePermissions: ["alerts.read"] },
      withRealtimeStore: true,
      currentReadingLoaded: true,
    });

    await expect.element(recentEntries()).toBeVisible();
    await expect.element(glucoseChart()).not.toBeInTheDocument();
  });

  it("keeps the chart, and claims no first reading, when the readings failed to load", async () => {
    // Loaded ahead, so the empty state would mount within the wait below if the check resolved.
    await import("#lib/components/dashboard/first-reading/FirstReadingEmptyState.svelte");
    await renderDashboard(features(), {
      data: noGlucose,
      withRealtimeStore: true,
      currentReadingLoaded: true,
      glucoseFailed: true,
    });

    await expect.element(glucoseChart()).toBeVisible();
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(page.getByTestId("first-reading-empty-state").elements()).toHaveLength(0);
    await expect.element(glucoseChart()).toBeVisible();
    await expect.element(glucoseChart()).toHaveAttribute("data-defer-drawing", "false");
  });

  it("draws the chart's plot straight away for a viewer without realtime data", async () => {
    await renderDashboard(features(), { withRealtimeStore: true });

    await expect.element(glucoseChart()).toHaveAttribute("data-defer-drawing", "false");
  });

  it("shows predictions on the chart by default", async () => {
    await renderDashboard(features());

    await expect.element(glucoseChart()).toHaveAttribute("data-show-predictions", "true");
  });

  it("hides predictions on the chart when the algorithm settings turn them off", async () => {
    uiSettings.predictionEnabled = false;
    await renderDashboard(features());

    await expect.element(glucoseChart()).toHaveAttribute("data-show-predictions", "false");
  });
});
