import { render } from "vitest-browser-svelte";
import type { ComponentProps } from "svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { WidgetId, type ConnectorStatusDto } from "@nocturne/api-client";
import { dashboardTopWidgets } from "#lib/stores/appearance-store.svelte.js";
import { transformChartData } from "@nocturne/charts/core";
import { releaseWatercolour } from "#lib/test-stubs/watercolour-deferral.svelte.js";

vi.mock("#lib/components/dashboard/index.js", async () => ({
  CurrentBGDisplay: (await import("#lib/test-stubs/CurrentBgDisplay.test-stub.svelte")).default,
  GlucoseChartCard: (await import("#lib/test-stubs/GlucoseChartCard.test-stub.svelte")).default,
  RecentEntriesCard: (await import("#lib/test-stubs/RecentEntriesCard.test-stub.svelte")).default,
  RecentTreatmentsCard: (await import("#lib/test-stubs/RecentTreatmentsCard.test-stub.svelte"))
    .default,
  WidgetGrid: (await import("./LoadingWidgetGrid.test.svelte")).default,
}));

vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () => remoteQuery(() => ({ features: {}, algorithm: {} })),
}));

/** A CGM connector set up on a new site that has not imported a reading yet. */
const waiting: ConnectorStatusDto = {
  id: "dexcom",
  name: "Dexcom Share",
  hasDatabaseConfig: true,
  totalEntries: 0,
};

vi.mock("#lib/api/generated/connectorStatus.generated.remote.js", () => ({
  getStatus: () => remoteQuery(() => [waiting]),
}));

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

import DashboardTourHarness from "./DashboardTourHarness.test.svelte";

type HarnessProps = ComponentProps<typeof DashboardTourHarness>;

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
  canViewRealtimeData: true,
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
      glucoseData: [],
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

const chartTip = () => page.getByRole("dialog", { name: "Interactive chart" });

/**
 * Whether a coach tip is on screen, each time that changes, sampled every few milliseconds, with
 * the active mark beside it.
 */
function watchTip(): { changes: string[]; stop: () => void } {
  const changes: string[] = [];
  let last = "";
  const read = () => {
    const shown = document.querySelector(".coach-popover") !== null;
    const key = document.querySelector('[data-testid="active-key"]')?.textContent ?? "?";
    const now = shown ? `tip on screen (${key})` : `no tip (${key})`;
    if (now !== last) changes.push((last = now));
  };
  read();
  const timer = setInterval(read, 5);
  return { changes, stop: () => clearInterval(timer) };
}

/** Lets the coach's 500 ms settle delay pass a few times, so a step it would raise has shown. */
const settle = () => new Promise((resolve) => setTimeout(resolve, 1500));

describe.each([
  { device: "phone", width: 390, height: 844, first: "current-bg", title: "Your glucose, live" },
  { device: "desktop", width: 1280, height: 900, first: "widgets", title: "Customisable widgets" },
])("dashboard quick tour on a new site with no CGM readings ($device)", (options) => {
  const { width, height, first, title } = options;

  beforeEach(async () => {
    releaseWatercolour();
    // The default top grid. The Current glucose widget in it carries the reading's mark once its
    // chunk has loaded; until then a wide page has no step for the reading.
    dashboardTopWidgets.hydrate([WidgetId.TirChart, WidgetId.Tdd, WidgetId.BgDelta]);
    await page.viewport(width, height);
  });

  it("does not point the tour at the chart while the waiting-for-first-reading card may replace it", async () => {
    const tip = watchTip();
    const screen = await render(DashboardTourHarness, {
      props: { data: pageData, currentReadingLoaded: false },
    });

    // The first-reading check is still loading: the chart is up, but the tour starts elsewhere.
    await expect.element(page.getByRole("dialog", { name: title })).toBeVisible();

    // The realtime store's starting read lands with nothing in it: the site has no readings yet.
    await screen.rerender({ currentReadingLoaded: true });
    await expect.element(page.getByTestId("first-reading-empty-state")).toBeVisible();
    await settle();
    tip.stop();

    // A tip the reader has not acted on stays up: it is neither withdrawn nor swapped for another.
    const shown = `tip on screen (quick-tour.${first})`;
    expect(tip.changes.slice(tip.changes.indexOf(shown))).toEqual([shown]);
    expect(tip.changes).not.toContain("tip on screen (quick-tour.chart)");
  });

  it("gives a viewer who may not read glucose no chart step, which describes readings", async () => {
    const tip = watchTip();
    await render(DashboardTourHarness, {
      props: {
        data: { ...pageData, effectivePermissions: ["treatments.read"] },
        currentReadingLoaded: false,
      },
    });

    await expect.element(page.getByRole("dialog", { name: title })).toBeVisible();
    await settle();
    tip.stop();

    expect(tip.changes).not.toContain("tip on screen (quick-tour.chart)");
  });

  it("shows the chart step once the first reading draws the chart", async () => {
    const screen = await render(DashboardTourHarness, {
      props: { data: pageData, currentReadingLoaded: true },
    });
    await expect.element(page.getByTestId("first-reading-empty-state")).toBeVisible();
    await expect.element(page.getByRole("dialog", { name: title })).toBeVisible();
    if (first !== "widgets") {
      await page.getByRole("button", { name: "Done", exact: true }).click();
    }
    await expect.element(page.getByRole("dialog", { name: "Customisable widgets" })).toBeVisible();
    await page.getByRole("button", { name: "Done", exact: true }).click();
    await settle();
    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();

    await screen.rerender({ readings: [{ mills: Date.now(), sgv: 120 }] });

    await expect.element(page.getByTestId("first-reading-empty-state")).not.toBeInTheDocument();
    await expect.element(chartTip()).toBeVisible();
  });
});
