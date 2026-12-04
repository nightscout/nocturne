import { render } from "vitest-browser-svelte";
import type { ComponentProps } from "svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import * as appState from "$app/state";

const beacon = vi.hoisted(() => ({ arrived: vi.fn((_routeId: string | null | undefined) => {}) }));
const navigation = vi.hoisted(() => ({
  callbacks: [] as Array<(nav: { to: { route: { id: string | null } } | null }) => void>,
}));

vi.mock("#lib/telemetry/page-view-beacon.js", () => ({ createPageViewBeacon: () => beacon }));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  afterNavigate: (callback: (typeof navigation.callbacks)[number]) => navigation.callbacks.push(callback),
}));

import RootLayoutHarness from "./RootLayoutHarness.test.svelte";
import Layout from "./+layout.svelte";

type LayoutData = ComponentProps<typeof Layout>["data"];

const PUBLIC_ROUTE = "/(wrapped-public)/wrapped-link/[token=wrappedToken]";
const APP_ROUTE = "/(authenticated)/reports/agp";

function layoutData(isWrappedHost: boolean): LayoutData {
  return { displayPreferences: [], displayLanguage: "en", isWrappedHost } as unknown as LayoutData;
}

function navigateTo(routeId: string) {
  for (const callback of navigation.callbacks) callback({ to: { route: { id: routeId } } });
}

describe("the root layout's page views", () => {
  beforeEach(() => {
    beacon.arrived.mockClear();
    navigation.callbacks.length = 0;
  });

  it("reports no view of a page on the wrapped host, on mount or on a navigation", async () => {
    appState.page.route.id = PUBLIC_ROUTE;

    render(RootLayoutHarness, { data: layoutData(true) });
    await expect.element(page.getByText("page content")).toBeVisible();
    navigateTo(PUBLIC_ROUTE);

    expect(beacon.arrived).not.toHaveBeenCalled();
  });

  it("reports the page by route id on any other host", async () => {
    appState.page.route.id = APP_ROUTE;

    render(RootLayoutHarness, { data: layoutData(false) });
    await expect.element(page.getByText("page content")).toBeVisible();
    navigateTo(APP_ROUTE);

    expect(beacon.arrived).toHaveBeenCalledWith(APP_ROUTE);
  });
});
