import { render } from "svelte/server";
import { describe, expect, it, vi } from "vitest";
import { pendingQuery, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { GlucoseStatus, WidgetId } from "@nocturne/api-client";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";

const mills = Date.now() - 3 * 60_000;

vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: () => pendingQuery() }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: () => pendingQuery(),
  getPredictionStatus: () => pendingQuery(),
}));
vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getChartOptions: () => pendingQuery(),
}));
vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () =>
    remoteQuery(() => ({ current: { mills, sgv: 104, status: GlucoseStatus.InRange } })),
}));
vi.mock("#lib/api/generated/batteries.generated.remote.js", () => ({
  getCurrentBatteryStatus: () => pendingQuery(),
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getMultiPeriodStatistics: () => pendingQuery(),
}));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => pendingQuery(),
  dismissSetupStrip: vi.fn(),
}));
vi.mock("#lib/api/generated/connectorStatus.generated.remote.js", () => ({
  getStatus: () => pendingQuery(),
}));
vi.mock("#lib/coach-marks/router.js", () => ({
  createCoachRouter: () => ({ beforeNavigate: () => {} }),
}));
vi.mock("#lib/api/ui-settings.remote.js", () => ({ getUiSettings: () => pendingQuery() }));

const { dashboardTopWidgets } = await import("#lib/stores/appearance-store.svelte.js");
const { default: Harness } = await import("./DashboardJoinHarness.test.svelte");
const { default: PhoneHarness } = await import("./PhoneDashboardHarness.test.svelte");
const { dashboardPageData } = await import("#lib/test-fixtures/dashboard-page-data.js");
const { page: appPage } = await import("$app/state");

async function rendered(wideWindow: boolean, widgets: WidgetId[]) {
  dashboardTopWidgets.hydrate(widgets as never);
  return await render(Harness, {
    props: {
      data: {
        effectivePermissions: ["*"],
        initialUiSettings: { features: {} },
        wideWindow,
      } as never,
      onstore: (store: RealtimeStore) => {
        store.currentReadingLoaded = true;
        store.entries = [{ _id: "newest", type: "sgv", mills, sgv: 104 }] as never;
      },
    },
  });
}

async function served(wideWindow: boolean, widgets: WidgetId[]) {
  const { body } = await rendered(wideWindow, widgets);
  return {
    field: body.includes("current-glucose-field"),
    tile: body.includes("current-glucose-tile"),
  };
}

describe("the document of a dashboard with Current glucose last", () => {
  const last = [WidgetId.TirChart, WidgetId.Tdd, WidgetId.BgDelta];

  it("holds the field for a wide window, so the page does not change when its scripts run", async () => {
    expect(await served(true, last)).toEqual({ field: true, tile: false });
  });

  it("asks no inline style of a content security policy for the box that sticks", async () => {
    const { body } = await rendered(true, last);
    const before = body.slice(0, body.indexOf('data-slot="glucose-field"'));
    const box = before.slice(before.lastIndexOf("lane"));
    expect(box).toContain('data-testid="current-glucose-field"');
    expect(box).not.toContain("style=");
  });

  it("holds the field alone for a phone, whatever the order", async () => {
    for (const widgets of [last, [WidgetId.BgDelta, WidgetId.TirChart], [WidgetId.Tdd]])
      expect(await served(false, widgets)).toEqual({ field: true, tile: false });
  });

  it.each([
    ["phone", false, 0],
    ["wide", true, 1],
  ])("has the menu of a phone in one place for a %s window", async (_, wideWindow, headers) => {
    dashboardTopWidgets.hydrate(last as never);
    const data = { ...dashboardPageData, wideWindow, streamedChartData: null };
    appPage.route.id = "/(authenticated)";
    appPage.data = data;
    const { body } = await render(PhoneHarness, {
      props: { layoutData: data, data, onstore: () => {} },
    });
    // The header of a phone is in the page of a wide window too, where a stylesheet hides it.
    expect(body.split('<header class="md:hidden').length - 1).toBe(headers);
    expect(body.split('data-part="leading"').length - 1).toBe(1 - headers);
  });

  it("holds the tile for a wide window in any other order", async () => {
    expect(await served(true, [...last].reverse())).toEqual({ field: false, tile: true });
  });
});
